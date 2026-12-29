using System.Net;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-239 (RR-API-17) acceptance through the real pipeline (account API app, real Identity + Postgres), design
    /// razor-removal §2.10 "Manage": each endpoint's happy path; anonymous → 401 ProblemDetails (never a redirect);
    /// wrong <c>currentPassword</c> → 400 <c>incorrect_password</c> counting toward lockout; recovery codes once and
    /// <c>no-store</c>; change-email to a taken address → identical 202; delete; the per-user AccountManage limit.
    /// The account-delete Stripe/Hangfire cleanup is unit-tested over the fake Stripe HTTP backend
    /// (<c>AccountDeletionServiceTests</c>). Every test owns its user (a GUID in the address).
    /// </summary>
    [Collection("app")]
    public class AccountManageTests
    {
        private const string Password = "Manage!Test-2026";
        private const string NewPassword = "Manage!Changed-2027";
        private const string IdentityCookie = ".AspNetCore.Identity.Application";
        private const string RememberBrowserCookie = "Identity.TwoFactorRememberMe";

        private readonly AppFixture _app;
        public AccountManageTests(AppFixture app) => _app = app;

        // ------------------------------------------------------------------ auth

        [Theory]
        [InlineData("GET", "/account/manage/profile", "application/json")]
        [InlineData("GET", "/account/manage/profile", "text/html")]
        [InlineData("GET", "/account/manage/2fa", "text/html,application/xhtml+xml")]
        [InlineData("PUT", "/account/manage/profile", "application/json")]
        [InlineData("POST", "/account/manage/change-password", "application/json")]
        [InlineData("POST", "/account/manage/2fa/authenticator", "application/json")]
        [InlineData("POST", "/account/manage/personal-data", "application/json")]
        [InlineData("POST", "/account/manage/delete", "application/json")]
        public async Task Anonymous_is_401_problem_details_never_a_redirect(string method, string path, string accept)
        {
            using var client = _app.CreateManageApiClient();
            var req = AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(new HttpMethod(method), path));
            if (method != "GET") req.Content = Json(new { currentPassword = Password, newPassword = NewPassword, phoneNumber = "1" });
            req.Headers.Accept.ParseAdd(accept);

            var res = await client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Null(res.Headers.Location);
            Assert.Equal(AccountProblems.ContentType, res.Content.Headers.ContentType?.MediaType);
            Assert.Equal(AccountErrorCodes.Unauthorized, await CodeOf(res));
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        }

        [Fact]
        public async Task A_jwt_alone_is_not_an_account_session()
        {
            var (email, _) = await CreateUserAsync();
            using var client = _app.CreateManageApiClient();
            var req = new HttpRequestMessage(HttpMethod.Get, "/account/manage/profile");
            req.Headers.Add("Cookie", "stac=" + _app.MintToken("subscriber", email, await UserIdAsync(email)));

            var res = await client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        [Fact]
        public async Task Post_without_the_csrf_header_is_403_before_the_session_check()
        {
            var session = await SignedInAsync();
            var req = new HttpRequestMessage(HttpMethod.Post, "/account/manage/personal-data") { Content = Json(new { currentPassword = Password }) };
            req.Headers.Add("Origin", AccountApiCsrf.SpaOrigin);

            var res = await session.SendRawAsync(req);

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(AccountErrorCodes.CsrfFailed, await CodeOf(res));
        }

        // ------------------------------------------------------------------ profile

        [Fact]
        public async Task Profile_get_and_put_phone_number()
        {
            var session = await SignedInAsync();

            var profile = await session.GetJsonAsync("/account/manage/profile");
            Assert.Equal(session.Email, profile.GetProperty("email").GetString());
            Assert.True(profile.GetProperty("emailConfirmed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, profile.GetProperty("phoneNumber").ValueKind);
            Assert.True(profile.GetProperty("hasPassword").GetBoolean());
            Assert.False(profile.GetProperty("twoFactorEnabled").GetBoolean());

            var put = await session.SendAsync(HttpMethod.Put, "/account/manage/profile", new { phoneNumber = "+48 600 700 800" });
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
            Assert.Equal("+48 600 700 800", (await session.GetJsonAsync("/account/manage/profile")).GetProperty("phoneNumber").GetString());

            var clear = await session.SendAsync(HttpMethod.Put, "/account/manage/profile", new { phoneNumber = (string?)null });
            Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await session.GetJsonAsync("/account/manage/profile")).GetProperty("phoneNumber").ValueKind);
        }

        [Fact]
        public async Task Profile_put_with_an_invalid_phone_is_400_validation_failed()
        {
            var session = await SignedInAsync();
            var res = await session.SendAsync(HttpMethod.Put, "/account/manage/profile", new { phoneNumber = "not a phone!" });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.ValidationFailed, await CodeOf(res));
        }

        // ------------------------------------------------------------------ password

        [Fact]
        public async Task Change_password_keeps_this_session_and_revokes_the_other_refresh_families()
        {
            var session = await SignedInAsync();
            var current = await SeedRefreshFamilyAsync(session.UserId);
            var other = await SeedRefreshFamilyAsync(session.UserId);
            session.Cookies["ltrt"] = current.Token;

            var res = await session.PostAsync("/account/manage/change-password", new { currentPassword = Password, newPassword = NewPassword });

            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.NotNull(SetCookie(res, IdentityCookie)); // RefreshSignInAsync re-issued the cookie
            Assert.Equal(HttpStatusCode.OK, (await session.GetAsync("/account/manage/profile")).StatusCode);
            Assert.False(await FamilyRevokedAsync(current.FamilyId));
            Assert.True(await FamilyRevokedAsync(other.FamilyId));

            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(session.Email, Password)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(session.Email, NewPassword)).StatusCode);
        }

        [Fact]
        public async Task Change_password_with_a_wrong_current_password_is_400_incorrect_password()
        {
            var session = await SignedInAsync();
            var res = await session.PostAsync("/account/manage/change-password", new { currentPassword = "Wrong!Password-1", newPassword = NewPassword });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(res));
            Assert.Equal(1, await AccessFailedCountAsync(session.Email));
        }

        [Fact]
        public async Task Change_password_to_a_weak_password_returns_the_identity_policy_codes()
        {
            var session = await SignedInAsync();
            var res = await session.PostAsync("/account/manage/change-password", new { currentPassword = Password, newPassword = "short" });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var body = await JsonAsync(res);
            Assert.Equal(AccountErrorCodes.ValidationFailed, body.GetProperty("code").GetString());
            var codes = body.GetProperty("errors").GetProperty("password").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(nameof(IdentityErrorDescriber.PasswordTooShort), codes);
        }

        // ------------------------------------------------------------------ step-up + lockout

        [Fact]
        public async Task Wrong_current_password_counts_toward_lockout_and_a_locked_account_is_refused_even_with_the_right_one()
        {
            var session = await SignedInAsync();

            for (var i = 0; i < 5; i++)
            {
                var wrong = await session.PostAsync("/account/manage/personal-data", new { currentPassword = "Wrong!Password-1" });
                Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
                Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(wrong));
            }
            Assert.True(await IsLockedOutAsync(session.Email));

            var right = await session.PostAsync("/account/manage/personal-data", new { currentPassword = Password });
            Assert.Equal(HttpStatusCode.BadRequest, right.StatusCode);
            Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(right));

            // The lockout notice of RR-API-13 fires for step-up lockouts too.
            Assert.NotEmpty(await _app.AccountApiEmails.WaitForAsync(m => m.To == session.Email));
        }

        [Fact]
        public async Task A_correct_step_up_resets_the_failure_count()
        {
            var session = await SignedInAsync();
            await session.PostAsync("/account/manage/personal-data", new { currentPassword = "Wrong!Password-1" });
            Assert.Equal(1, await AccessFailedCountAsync(session.Email));

            Assert.Equal(HttpStatusCode.OK, (await session.PostAsync("/account/manage/personal-data", new { currentPassword = Password })).StatusCode);
            Assert.Equal(0, await AccessFailedCountAsync(session.Email));
        }

        [Fact]
        public async Task Password_checking_endpoints_share_the_per_user_AccountManage_limit()
        {
            var session = await SignedInAsync();
            for (var i = 0; i < 10; i++)
                Assert.Equal(HttpStatusCode.OK, (await session.PostAsync("/account/manage/personal-data", new { currentPassword = Password })).StatusCode);

            var limited = await session.PostAsync("/account/manage/2fa/recovery-codes", new { currentPassword = Password });

            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(AccountErrorCodes.RateLimited, await CodeOf(limited));
            Assert.NotNull(limited.Headers.RetryAfter);

            // Per user: another account is unaffected.
            var other = await SignedInAsync();
            Assert.Equal(HttpStatusCode.OK, (await other.PostAsync("/account/manage/personal-data", new { currentPassword = Password })).StatusCode);
        }

        // ------------------------------------------------------------------ email

        [Fact]
        public async Task Change_email_sends_a_link_and_confirming_it_changes_email_and_user_name()
        {
            var session = await SignedInAsync();
            var newEmail = $"manage-new-{Guid.NewGuid():N}@test.local";

            var res = await session.PostAsync("/account/manage/change-email", new { newEmail, currentPassword = Password });

            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            Assert.Equal("{\"status\":\"check_email\"}", await res.Content.ReadAsStringAsync());
            var mail = Assert.Single(_app.ManageMail.To(newEmail));
            Assert.Equal("email-change", mail.Purpose);
            Assert.Empty(_app.ManageMail.To(session.Email));
            var query = QueryHelpers.ParseQuery(new Uri(mail.Link!).Query);

            // Anonymous confirm (another browser): no session is created.
            using var anonymous = _app.CreateManageApiClient();
            var confirm = await anonymous.SendAsync(Spa(HttpMethod.Post, "/account/confirm-email-change",
                new { userId = query["userId"].ToString(), email = query["email"].ToString(), code = query["code"].ToString() }));
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
            Assert.Equal("{\"status\":\"confirmed\"}", await confirm.Content.ReadAsStringAsync());
            Assert.Null(SetCookie(confirm, IdentityCookie));

            using (var scope = _app.ManageApiServices.CreateScope())
            {
                var user = (await scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>().FindByIdAsync(session.UserId))!;
                Assert.Equal(newEmail, user.Email);
                Assert.Equal(newEmail, user.UserName);
                Assert.True(user.EmailConfirmed);
            }
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(newEmail, Password)).StatusCode);

            // The link is single use (the security stamp rotated).
            var again = await anonymous.SendAsync(Spa(HttpMethod.Post, "/account/confirm-email-change",
                new { userId = query["userId"].ToString(), email = query["email"].ToString(), code = query["code"].ToString() }));
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidOrExpiredLink, await CodeOf(again));
        }

        [Fact]
        public async Task Change_email_to_a_taken_address_is_the_same_202_and_only_notifies_that_address()
        {
            var session = await SignedInAsync();
            var (taken, _) = await CreateUserAsync();
            var free = $"manage-free-{Guid.NewGuid():N}@test.local";

            var toTaken = await session.PostAsync("/account/manage/change-email", new { newEmail = taken, currentPassword = Password });
            var toFree = await session.PostAsync("/account/manage/change-email", new { newEmail = free, currentPassword = Password });

            Assert.Equal(HttpStatusCode.Accepted, toTaken.StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, toFree.StatusCode);
            Assert.Equal(await toFree.Content.ReadAsStringAsync(), await toTaken.Content.ReadAsStringAsync());
            Assert.Equal(toFree.Content.Headers.ContentType?.ToString(), toTaken.Content.Headers.ContentType?.ToString());

            var notice = Assert.Single(_app.ManageMail.To(taken));
            Assert.Equal("email-change-address-taken", notice.Purpose);
            Assert.Null(notice.Link);
            Assert.Equal(session.Email, (await session.GetJsonAsync("/account/manage/profile")).GetProperty("email").GetString());
        }

        [Fact]
        public async Task Change_email_to_the_same_address_is_400_email_unchanged()
        {
            var session = await SignedInAsync();
            var res = await session.PostAsync("/account/manage/change-email", new { newEmail = session.Email.ToUpperInvariant(), currentPassword = Password });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.EmailUnchanged, await CodeOf(res));
        }

        [Fact]
        public async Task Change_email_with_a_wrong_password_is_400_and_sends_nothing()
        {
            var session = await SignedInAsync();
            var newEmail = $"manage-nope-{Guid.NewGuid():N}@test.local";
            var res = await session.PostAsync("/account/manage/change-email", new { newEmail, currentPassword = "Wrong!Password-1" });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(res));
            Assert.Empty(_app.ManageMail.To(newEmail));
        }

        [Theory]
        [InlineData("not-base64!!")]
        [InlineData("d3Jvbmc")] // "wrong"
        public async Task Confirm_email_change_with_a_bad_code_is_400(string code)
        {
            var (email, userId) = await CreateUserAsync();
            using var anonymous = _app.CreateManageApiClient();
            var res = await anonymous.SendAsync(Spa(HttpMethod.Post, "/account/confirm-email-change",
                new { userId, email = $"other-{Guid.NewGuid():N}@test.local", code }));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidOrExpiredLink, await CodeOf(res));

            var unknownUser = await anonymous.SendAsync(Spa(HttpMethod.Post, "/account/confirm-email-change",
                new { userId = Guid.NewGuid().ToString(), email, code = "d3Jvbmc" }));
            Assert.Equal(HttpStatusCode.BadRequest, unknownUser.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidOrExpiredLink, await CodeOf(unknownUser));
        }

        [Fact]
        public async Task Send_verification_email_mails_an_unconfirmed_address_and_is_202_either_way()
        {
            var session = await SignedInAsync();

            var confirmed = await session.PostAsync("/account/manage/send-verification-email", new { });
            Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
            Assert.Empty(_app.ManageMail.To(session.Email));

            using (var scope = _app.ManageApiServices.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var user = (await users.FindByIdAsync(session.UserId))!;
                user.EmailConfirmed = false;
                Assert.True((await users.UpdateAsync(user)).Succeeded);
            }

            var unconfirmed = await session.PostAsync("/account/manage/send-verification-email", new { });
            Assert.Equal(HttpStatusCode.Accepted, unconfirmed.StatusCode);
            Assert.Equal(await confirmed.Content.ReadAsStringAsync(), await unconfirmed.Content.ReadAsStringAsync());
            var mail = Assert.Single(_app.ManageMail.To(session.Email));
            Assert.Equal("account-activation", mail.Purpose);
            Assert.StartsWith($"{AppFixture.SpaBase}/account/confirm-email?", mail.Link);
        }

        // ------------------------------------------------------------------ 2FA

        [Fact]
        public async Task Authenticator_setup_verify_and_recovery_codes_appear_exactly_once()
        {
            var session = await SignedInAsync();

            var status = await session.GetJsonAsync("/account/manage/2fa");
            Assert.False(status.GetProperty("enabled").GetBoolean());
            Assert.Equal(0, status.GetProperty("recoveryCodesLeft").GetInt32());
            Assert.False(status.GetProperty("browserRemembered").GetBoolean());

            var setupRes = await session.PostAsync("/account/manage/2fa/authenticator", new { });
            Assert.Equal(HttpStatusCode.OK, setupRes.StatusCode);
            var setup = await JsonAsync(setupRes);
            var sharedKey = setup.GetProperty("sharedKey").GetString()!;
            var uri = setup.GetProperty("authenticatorUri").GetString()!;
            Assert.StartsWith("otpauth://totp/", uri);
            Assert.Contains("secret=" + sharedKey.Replace(" ", string.Empty).ToUpperInvariant(), uri);

            // A second call never resets the key.
            var again = await JsonAsync(await session.PostAsync("/account/manage/2fa/authenticator", new { }));
            Assert.Equal(sharedKey, again.GetProperty("sharedKey").GetString());

            var wrong = await session.PostAsync("/account/manage/2fa/authenticator/verify", new { code = WrongCode(sharedKey) });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidTwoFactorCode, await CodeOf(wrong));

            var verify = await session.PostAsync("/account/manage/2fa/authenticator/verify", new { code = Totp.Compute(sharedKey) });
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
            Assert.Equal("no-store", verify.Headers.CacheControl?.ToString());
            var verifyBody = await verify.Content.ReadAsStringAsync();
            var codes = JsonDocument.Parse(verifyBody).RootElement.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Equal(10, codes.Count);

            // Never retrievable again: the status endpoint has only the count, and a second verify returns null.
            var statusRes = await session.GetAsync("/account/manage/2fa");
            var statusBody = await statusRes.Content.ReadAsStringAsync();
            Assert.Equal("no-store", statusRes.Headers.CacheControl?.ToString());
            Assert.DoesNotContain(codes[0], statusBody);
            var enabled = JsonDocument.Parse(statusBody).RootElement;
            Assert.True(enabled.GetProperty("enabled").GetBoolean());
            Assert.Equal(10, enabled.GetProperty("recoveryCodesLeft").GetInt32());
            var profileBody = await (await session.GetAsync("/account/manage/profile")).Content.ReadAsStringAsync();
            Assert.DoesNotContain(codes[0], profileBody);

            var reverify = await session.PostAsync("/account/manage/2fa/authenticator/verify", new { code = Totp.Compute(sharedKey) });
            Assert.Equal(HttpStatusCode.OK, reverify.StatusCode);
            Assert.Equal("{\"recoveryCodes\":null}", await reverify.Content.ReadAsStringAsync());

            // The codes work for the recovery sign-in.
            var login = await LoginClientAsync(session.Email);
            var recovery = await login.PostAsync("/account/login/recovery", new { recoveryCode = codes[0] });
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        }

        [Fact]
        public async Task Regenerate_recovery_codes_returns_a_new_set_once_and_invalidates_the_old_one()
        {
            var session = await SignedInAsync();
            var oldCodes = await EnableTwoFactorAsync(session);

            var res = await session.PostAsync("/account/manage/2fa/recovery-codes", new { currentPassword = Password });

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
            var codes = (await JsonAsync(res)).GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Equal(10, codes.Count);
            Assert.Empty(codes.Intersect(oldCodes));

            var login = await LoginClientAsync(session.Email);
            Assert.Equal(HttpStatusCode.Unauthorized, (await login.PostAsync("/account/login/recovery", new { recoveryCode = oldCodes[0] })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await login.PostAsync("/account/login/recovery", new { recoveryCode = codes[0] })).StatusCode);
        }

        [Fact]
        public async Task Regenerate_recovery_codes_without_2fa_is_400_two_factor_not_enabled()
        {
            var session = await SignedInAsync();
            var res = await session.PostAsync("/account/manage/2fa/recovery-codes", new { currentPassword = Password });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.TwoFactorNotEnabled, await CodeOf(res));
        }

        [Fact]
        public async Task Disable_2fa_needs_the_password()
        {
            var session = await SignedInAsync();
            await EnableTwoFactorAsync(session);

            var wrong = await session.PostAsync("/account/manage/2fa/disable", new { currentPassword = "Wrong!Password-1" });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(wrong));
            Assert.True((await session.GetJsonAsync("/account/manage/2fa")).GetProperty("enabled").GetBoolean());

            var res = await session.PostAsync("/account/manage/2fa/disable", new { currentPassword = Password });
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.False((await session.GetJsonAsync("/account/manage/2fa")).GetProperty("enabled").GetBoolean());
        }

        [Fact]
        public async Task Reset_authenticator_disables_2fa_and_replaces_the_key()
        {
            var session = await SignedInAsync();
            await EnableTwoFactorAsync(session);
            var before = (await JsonAsync(await session.PostAsync("/account/manage/2fa/authenticator", new { }))).GetProperty("sharedKey").GetString();

            var res = await session.PostAsync("/account/manage/2fa/authenticator/reset", new { currentPassword = Password });

            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.False((await session.GetJsonAsync("/account/manage/2fa")).GetProperty("enabled").GetBoolean());
            var after = (await JsonAsync(await session.PostAsync("/account/manage/2fa/authenticator", new { }))).GetProperty("sharedKey").GetString();
            Assert.NotEqual(before, after);
        }

        [Fact]
        public async Task Forget_browser_deletes_the_remember_me_cookie()
        {
            var session = await SignedInAsync();
            var res = await session.PostAsync("/account/manage/2fa/forget-browser", new { });
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.True(IsDeletion(SetCookie(res, RememberBrowserCookie)));
        }

        // ------------------------------------------------------------------ personal data + delete

        [Fact]
        public async Task Personal_data_is_a_json_attachment()
        {
            var session = await SignedInAsync();

            var res = await session.PostAsync("/account/manage/personal-data", new { currentPassword = Password });

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("application/json", res.Content.Headers.ContentType?.MediaType);
            Assert.Equal("attachment; filename=PersonalData.json", res.Content.Headers.ContentDisposition?.ToString());
            var data = await JsonAsync(res);
            Assert.Equal(session.Email, data.GetProperty("Email").GetString());
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        }

        [Fact]
        public async Task Delete_removes_the_user_and_refresh_tokens_and_clears_the_cookies()
        {
            var session = await SignedInAsync();
            var family = await SeedRefreshFamilyAsync(session.UserId);
            session.Cookies["ltrt"] = family.Token;
            session.Cookies["stac"] = "x";

            var wrong = await session.PostAsync("/account/manage/delete", new { currentPassword = "Wrong!Password-1" });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Equal(AccountErrorCodes.IncorrectPassword, await CodeOf(wrong));
            Assert.NotNull(await UserIdOrNullAsync(session.Email));

            var cookieBefore = session.Cookies[IdentityCookie];
            var res = await session.PostAsync("/account/manage/delete", new { currentPassword = Password });

            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.True(IsDeletion(SetCookie(res, IdentityCookie)));
            Assert.True(IsDeletion(SetCookie(res, "ltrt")));
            Assert.True(IsDeletion(SetCookie(res, "stac")));
            Assert.Null(await UserIdOrNullAsync(session.Email));
            using (var scope = _app.ManageApiServices.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.False(await db.RefreshTokens.AnyAsync(t => t.UserId == session.UserId));
            }

            // The old session cookie no longer opens anything.
            session.Cookies.Clear();
            session.Cookies[IdentityCookie] = cookieBefore;
            Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/account/manage/profile")).StatusCode);
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>A jar-less client plus the cookies it carries; Set-Cookie answers are applied after each request.</summary>
        private sealed class Session
        {
            private readonly HttpClient _client;
            public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);
            public string Email { get; }
            public string UserId { get; }

            public Session(HttpClient client, string email, string userId)
            {
                _client = client;
                Email = email;
                UserId = userId;
            }

            public async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage req)
            {
                if (Cookies.Count > 0) req.Headers.Add("Cookie", string.Join("; ", Cookies.Select(kv => $"{kv.Key}={kv.Value}")));
                if (req.Headers.Accept.Count == 0) req.Headers.Accept.ParseAdd("application/json");
                var res = await _client.SendAsync(req);
                if (res.Headers.TryGetValues("Set-Cookie", out var setCookies))
                    foreach (var sc in setCookies)
                    {
                        var (name, value) = (sc.Split(';')[0].Split('=', 2)[0], sc.Split(';')[0].Split('=', 2)[1]);
                        if (IsDeletion(sc)) Cookies.Remove(name); else Cookies[name] = value;
                    }
                return res;
            }

            public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body)
                => SendRawAsync(Spa(method, url, body));

            public Task<HttpResponseMessage> PostAsync(string url, object body) => SendAsync(HttpMethod.Post, url, body);

            public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(HttpMethod.Get, url, null);

            public async Task<JsonElement> GetJsonAsync(string url)
            {
                var res = await GetAsync(url);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                return await JsonAsync(res);
            }
        }

        private async Task<Session> SignedInAsync()
        {
            var (email, _) = await CreateUserAsync();
            var session = await LoginClientAsync(email);
            Assert.True(session.Cookies.ContainsKey(IdentityCookie));
            return session;
        }

        /// <summary>A session after the password step (signed in, or holding the partial 2FA cookie).</summary>
        private async Task<Session> LoginClientAsync(string email)
        {
            var session = new Session(_app.CreateManageApiClient(), email, await UserIdAsync(email));
            var res = await session.PostAsync("/account/login", new { email, password = Password, rememberMe = false });
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return session;
        }

        private async Task<HttpResponseMessage> LoginAsync(string email, string password)
        {
            using var client = _app.CreateManageApiClient();
            return await client.SendAsync(Spa(HttpMethod.Post, "/account/login", new { email, password, rememberMe = false }));
        }

        private static async Task<List<string>> EnableTwoFactorAsync(Session session)
        {
            var key = (await JsonAsync(await session.PostAsync("/account/manage/2fa/authenticator", new { }))).GetProperty("sharedKey").GetString()!;
            var verify = await session.PostAsync("/account/manage/2fa/authenticator/verify", new { code = Totp.Compute(key) });
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
            return (await JsonAsync(verify)).GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        }

        private async Task<(string Email, string UserId)> CreateUserAsync()
        {
            var email = $"manage-{Guid.NewGuid():N}@test.local";
            using var scope = _app.ManageApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            return (email, user.Id);
        }

        private async Task<string> UserIdAsync(string email) => (await UserIdOrNullAsync(email))!;

        private async Task<string?> UserIdOrNullAsync(string email)
        {
            using var scope = _app.ManageApiServices.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>().FindByEmailAsync(email))?.Id;
        }

        private async Task<bool> IsLockedOutAsync(string email)
        {
            using var scope = _app.ManageApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return await users.IsLockedOutAsync((await users.FindByEmailAsync(email))!);
        }

        private async Task<int> AccessFailedCountAsync(string email)
        {
            using var scope = _app.ManageApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return await users.GetAccessFailedCountAsync((await users.FindByEmailAsync(email))!);
        }

        private async Task<(Guid FamilyId, string Token)> SeedRefreshFamilyAsync(string userId)
        {
            using var scope = _app.ManageApiServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var family = Guid.NewGuid();
            var token = $"manage-ltrt-{Guid.NewGuid():N}";
            db.RefreshTokens.Add(new RefreshTokenDAO
            {
                Id = Guid.NewGuid(), Token = token, UserId = userId, CreatedAt = DateTime.UtcNow,
                Expires = DateTime.UtcNow.AddHours(8), IsRevoked = false, FamilyId = family,
            });
            await db.SaveChangesAsync();
            return (family, token);
        }

        private async Task<bool> FamilyRevokedAsync(Guid familyId)
        {
            using var scope = _app.ManageApiServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.RefreshTokens.Where(t => t.FamilyId == familyId).AllAsync(t => t.IsRevoked);
        }

        /// <summary>A 6-digit code that is not the current TOTP.</summary>
        private static string WrongCode(string key) => Totp.Compute(key) == "000000" ? "111111" : "000000";

        private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        private static HttpRequestMessage Spa(HttpMethod method, string url, object? body)
        {
            var req = new HttpRequestMessage(method, url);
            if (body != null) req.Content = Json(body);
            req.Headers.Accept.ParseAdd("application/json");
            return AccountApiCsrf.AddSpaHeaders(req);
        }

        private static async Task<JsonElement> JsonAsync(HttpResponseMessage res)
            => JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();

        private static async Task<string?> CodeOf(HttpResponseMessage res)
            => (await JsonAsync(res)).GetProperty("code").GetString();

        private static string? SetCookie(HttpResponseMessage res, string name)
            => res.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.LastOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal))
                : null;

        private static bool IsDeletion(string? setCookie)
            => setCookie != null && setCookie.Split(';').Skip(1).Select(p => p.Trim().ToLowerInvariant())
                .Any(a => a.StartsWith("expires=") && a.Contains("1970"));
    }
}
