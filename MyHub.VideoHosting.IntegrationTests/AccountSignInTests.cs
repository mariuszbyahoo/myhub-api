using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-235 (RR-API-13) acceptance through the real pipeline (account API app, real Identity + Postgres): login, 2FA,
    /// recovery code, session, logout, password lockout and the admin lockout alert (A3).
    /// </summary>
    [Collection("app")]
    public class AccountSignInTests
    {
        private const string Password = "SignIn!Test-2026";
        private const string IdentityCookie = ".AspNetCore.Identity.Application";
        private const string TwoFactorUserIdCookie = "Identity.TwoFactorUserId";
        private const string TwoFactorRememberMeCookie = "Identity.TwoFactorRememberMe";

        private readonly AppFixture _app;
        public AccountSignInTests(AppFixture app) => _app = app;

        // ------------------------------------------------------------------ login

        [Fact]
        public async Task Signed_in_sets_a_host_only_HttpOnly_Secure_Lax_session_cookie_and_no_token()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();

            var res = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Equal("{\"status\":\"signed_in\",\"next\":null}", body);
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());

            var cookie = SetCookie(res, IdentityCookie);
            Assert.NotNull(cookie);
            var attrs = Attributes(cookie!);
            Assert.Contains("httponly", attrs);
            Assert.Contains("secure", attrs);
            Assert.Contains("samesite=lax", attrs);
            Assert.Contains("path=/", attrs);
            Assert.DoesNotContain(attrs, a => a.StartsWith("domain="));
            Assert.DoesNotContain(attrs, a => a.StartsWith("expires=") || a.StartsWith("max-age="));
            Assert.False(SetCookie(res, "stac") != null || SetCookie(res, "ltrt") != null, "login must not issue tokens");

            var session = await GetJsonAsync(client, "/account/session");
            Assert.True(session.GetProperty("authenticated").GetBoolean());
            Assert.Equal(email, session.GetProperty("email").GetString());
            Assert.True(session.GetProperty("emailConfirmed").GetBoolean());
            Assert.False(session.GetProperty("twoFactorPending").GetBoolean());
        }

        [Fact]
        public async Task RememberMe_gives_a_persistent_cookie()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();

            var res = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = true });

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains(Attributes(SetCookie(res, IdentityCookie)!), a => a.StartsWith("expires="));
        }

        [Fact]
        public async Task Anonymous_session_is_unauthenticated_without_email()
        {
            using var client = NewClient();
            var session = await GetJsonAsync(client, "/account/session");
            Assert.False(session.GetProperty("authenticated").GetBoolean());
            Assert.False(session.GetProperty("twoFactorPending").GetBoolean());
            Assert.False(session.TryGetProperty("email", out _));
            Assert.False(session.TryGetProperty("emailConfirmed", out _));
        }

        [Fact]
        public async Task Unknown_email_and_wrong_password_are_indistinguishable()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();

            var unknown = await PostAsync(client, "/account/login", new { email = $"nobody-{Guid.NewGuid():N}@test.local", password = Password, rememberMe = false });
            var wrong = await PostAsync(client, "/account/login", new { email, password = "Wrong!Password-1", rememberMe = false });

            await AssertSameProblem(unknown, wrong, HttpStatusCode.Unauthorized, AccountErrorCodes.InvalidCredentials);
        }

        [Fact]
        public async Task Five_failures_lock_the_account_and_locked_is_indistinguishable_from_a_wrong_password()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();

            HttpResponseMessage? wrong = null;
            for (var i = 0; i < 5; i++)
            {
                wrong = await PostAsync(client, "/account/login", new { email, password = "Wrong!Password-1", rememberMe = false });
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            }
            Assert.True(await IsLockedOutAsync(email));

            var locked = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            await AssertSameProblem(wrong!, locked, HttpStatusCode.Unauthorized, AccountErrorCodes.InvalidCredentials);
            Assert.Null(SetCookie(locked, IdentityCookie));

            // The account's own notice: one mail for this lockout window.
            var notices = await _app.AccountApiEmails.WaitForAsync(m => m.To == email);
            Assert.Single(notices);
        }

        [Fact]
        public async Task Email_not_confirmed_only_after_the_password_verified()
        {
            var email = await CreateUserAsync(emailConfirmed: false);
            using var client = NewClient();

            var wrong = await PostAsync(client, "/account/login", new { email, password = "Wrong!Password-1", rememberMe = false });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidCredentials, await CodeOf(wrong));

            var right = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            Assert.Equal(HttpStatusCode.Forbidden, right.StatusCode);
            Assert.Equal(AccountErrorCodes.EmailNotConfirmed, await CodeOf(right));
            Assert.Null(SetCookie(right, IdentityCookie));
        }

        [Fact]
        public async Task Login_while_signed_in_as_the_same_user_is_idempotent()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false })).StatusCode);

            var again = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });

            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.Equal("{\"status\":\"signed_in\",\"next\":null}", await again.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task Login_without_the_csrf_header_is_403()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();
            var req = new HttpRequestMessage(HttpMethod.Post, "/account/login") { Content = Json(new { email, password = Password }) };
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(AccountErrorCodes.CsrfFailed, await CodeOf(res));
        }

        // ------------------------------------------------------------------ 2FA

        [Fact]
        public async Task Totp_second_step_signs_in_and_remember_browser_skips_it_next_time()
        {
            var (email, key, _) = await CreateTwoFactorUserAsync();
            using var client = NewClient();

            var first = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal("{\"status\":\"two_factor_required\"}", await first.Content.ReadAsStringAsync());
            Assert.Null(SetCookie(first, IdentityCookie));
            var partial = SetCookie(first, TwoFactorUserIdCookie);
            Assert.NotNull(partial);
            Assert.Contains("samesite=lax", Attributes(partial!));
            Assert.Contains("secure", Attributes(partial!));
            Assert.Contains("httponly", Attributes(partial!));

            var pending = await GetJsonAsync(client, "/account/session");
            Assert.False(pending.GetProperty("authenticated").GetBoolean());
            Assert.True(pending.GetProperty("twoFactorPending").GetBoolean());

            var second = await PostAsync(client, "/account/login/2fa", new { code = Totp.Compute(key), rememberMe = false, rememberBrowser = true });
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal("{\"status\":\"signed_in\",\"next\":null}", await second.Content.ReadAsStringAsync());
            Assert.NotNull(SetCookie(second, IdentityCookie));
            var remember = SetCookie(second, TwoFactorRememberMeCookie);
            Assert.NotNull(remember);
            Assert.Contains("samesite=lax", Attributes(remember!));
            Assert.Contains("secure", Attributes(remember!));

            // Logout keeps the remember-browser cookie; the next password login skips the second step.
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, "/account/logout", new { })).StatusCode);
            var next = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            Assert.Equal("{\"status\":\"signed_in\",\"next\":null}", await next.Content.ReadAsStringAsync());
            Assert.NotNull(SetCookie(next, IdentityCookie));
        }

        [Fact]
        public async Task Second_step_without_a_partial_cookie_is_two_factor_session_expired()
        {
            using var client = NewClient();
            var totp = await PostAsync(client, "/account/login/2fa", new { code = "123456", rememberMe = false, rememberBrowser = false });
            Assert.Equal(HttpStatusCode.Unauthorized, totp.StatusCode);
            Assert.Equal(AccountErrorCodes.TwoFactorSessionExpired, await CodeOf(totp));

            var recovery = await PostAsync(client, "/account/login/recovery", new { recoveryCode = "abcde-fghij" });
            Assert.Equal(HttpStatusCode.Unauthorized, recovery.StatusCode);
            Assert.Equal(AccountErrorCodes.TwoFactorSessionExpired, await CodeOf(recovery));
        }

        [Fact]
        public async Task Second_step_with_an_expired_partial_cookie_is_two_factor_session_expired()
        {
            var (email, key, _) = await CreateTwoFactorUserAsync();
            var userId = await UserIdAsync(email);

            // A genuine, correctly protected Identity.TwoFactorUserId ticket whose lifetime is over.
            var options = _app.AccountApiServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.TwoFactorUserIdScheme);
            var identity = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
            identity.AddClaim(new Claim(ClaimTypes.Name, userId));
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity),
                new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-20), ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-10) },
                IdentityConstants.TwoFactorUserIdScheme);
            var expired = options.TicketDataFormat.Protect(ticket);

            using var raw = RawClient();
            var req = SpaRequest(HttpMethod.Post, "/account/login/2fa", new { code = Totp.Compute(key), rememberMe = false, rememberBrowser = false });
            req.Headers.Add("Cookie", $"{TwoFactorUserIdCookie}={expired}");
            var res = await raw.SendAsync(req);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal(AccountErrorCodes.TwoFactorSessionExpired, await CodeOf(res));
        }

        [Fact]
        public async Task Five_wrong_codes_lock_the_account_and_then_a_correct_code_is_refused()
        {
            var (email, key, _) = await CreateTwoFactorUserAsync();
            using var client = NewClient();
            await PasswordStepAsync(client, email);

            for (var i = 0; i < 5; i++)
            {
                var wrong = await PostAsync(client, "/account/login/2fa", new { code = WrongCode(key), rememberMe = false, rememberBrowser = false });
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
                Assert.Equal(AccountErrorCodes.InvalidTwoFactorCode, await CodeOf(wrong));
            }
            Assert.True(await IsLockedOutAsync(email));

            var correct = await PostAsync(client, "/account/login/2fa", new { code = Totp.Compute(key), rememberMe = false, rememberBrowser = false });
            Assert.Equal(HttpStatusCode.Unauthorized, correct.StatusCode);
            Assert.Equal(AccountErrorCodes.InvalidTwoFactorCode, await CodeOf(correct));
            Assert.Null(SetCookie(correct, IdentityCookie));
        }

        [Fact]
        public async Task Recovery_code_signs_in_once_and_is_refused_the_second_time()
        {
            var (email, _, codes) = await CreateTwoFactorUserAsync();

            using (var client = NewClient())
            {
                await PasswordStepAsync(client, email);
                var res = await PostAsync(client, "/account/login/recovery", new { recoveryCode = codes[0] });
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("{\"status\":\"signed_in\",\"next\":null}", await res.Content.ReadAsStringAsync());
                Assert.NotNull(SetCookie(res, IdentityCookie));
            }

            using (var client = NewClient())
            {
                await PasswordStepAsync(client, email);
                var reuse = await PostAsync(client, "/account/login/recovery", new { recoveryCode = codes[0] });
                Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
                Assert.Equal(AccountErrorCodes.InvalidRecoveryCode, await CodeOf(reuse));
                Assert.Null(SetCookie(reuse, IdentityCookie));
            }
        }

        // ------------------------------------------------------------------ admin lockout alert (A3)

        [Fact]
        public async Task Admin_lockout_logs_event_4101_once_and_mails_AdminEmail_once()
        {
            var email = await CreateUserAsync(role: RoleNames.Admin);
            var userId = await UserIdAsync(email);
            using var client = NewClient();

            for (var i = 0; i < 7; i++) // 5 to lock, 2 more while locked: still one alert
                await PostAsync(client, "/account/login", new { email, password = "Wrong!Password-1", rememberMe = false });
            Assert.True(await IsLockedOutAsync(email));

            var alerts = AdminLockoutLogs(userId);
            var alert = Assert.Single(alerts);
            Assert.Equal(LogLevel.Warning, alert.Level);
            Assert.Equal("AdminAccountLockedOut", alert.EventId.Name);
            Assert.DoesNotContain(email, alert.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Wrong!Password-1", alert.Message);

            Assert.NotEmpty(await _app.AccountApiEmails.WaitForAsync(m => m.To == AppFixture.AdminEmail && m.Message.Contains(userId)));
            await Task.Delay(500); // give a (wrong) second background send the chance to show up
            Assert.Single(_app.AccountApiEmails.Sent, m => m.To == AppFixture.AdminEmail && m.Message.Contains(userId));
        }

        [Fact]
        public async Task Admin_lockout_through_wrong_2fa_codes_also_alerts()
        {
            var (email, key, _) = await CreateTwoFactorUserAsync(role: RoleNames.Admin);
            var userId = await UserIdAsync(email);
            using var client = NewClient();
            await PasswordStepAsync(client, email);

            for (var i = 0; i < 5; i++)
                await PostAsync(client, "/account/login/2fa", new { code = WrongCode(key), rememberMe = false, rememberBrowser = false });

            Assert.Single(AdminLockoutLogs(userId));
            Assert.NotEmpty(await _app.AccountApiEmails.WaitForAsync(m => m.To == AppFixture.AdminEmail && m.Message.Contains(userId)));
        }

        [Fact]
        public async Task Non_admin_lockout_triggers_neither_the_event_nor_the_admin_mail()
        {
            var email = await CreateUserAsync();
            var userId = await UserIdAsync(email);
            using var client = NewClient();

            for (var i = 0; i < 5; i++)
                await PostAsync(client, "/account/login", new { email, password = "Wrong!Password-1", rememberMe = false });
            Assert.True(await IsLockedOutAsync(email));

            Assert.NotEmpty(await _app.AccountApiEmails.WaitForAsync(m => m.To == email)); // background sends have run
            Assert.Empty(AdminLockoutLogs(userId));
            Assert.DoesNotContain(_app.AccountApiEmails.Sent, m => m.To == AppFixture.AdminEmail && m.Message.Contains(userId));
        }

        // ------------------------------------------------------------------ logout

        [Fact]
        public async Task Logout_is_204_revokes_the_presented_refresh_family_and_clears_the_cookies()
        {
            var email = await CreateUserAsync();
            var userId = await UserIdAsync(email);
            using var client = NewClient();
            var login = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            var identityValue = CookieValue(SetCookie(login, IdentityCookie)!);

            var (familyA, tokenA) = await SeedRefreshFamilyAsync(userId);
            var (familyB, _) = await SeedRefreshFamilyAsync(userId);

            using var raw = RawClient();
            var req = SpaRequest(HttpMethod.Post, "/account/logout", new { });
            req.Headers.Add("Cookie", $"{IdentityCookie}={identityValue}; ltrt={tokenA}; stac=any-access-token");
            var res = await raw.SendAsync(req);

            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.True(IsDeletion(SetCookie(res, IdentityCookie)), "Identity cookie not cleared");
            Assert.True(IsDeletion(SetCookie(res, "ltrt")), "ltrt not cleared");
            Assert.True(IsDeletion(SetCookie(res, "stac")), "stac not cleared");
            foreach (var name in new[] { "ltrt", "stac" })
            {
                var attrs = Attributes(SetCookie(res, name)!);
                Assert.Contains("samesite=lax", attrs);
                Assert.DoesNotContain(attrs, a => a.StartsWith("domain="));
            }

            using (var scope = _app.AccountApiServices.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.All(await db.RefreshTokens.AsNoTracking().Where(t => t.FamilyId == familyA).ToListAsync(), t => Assert.True(t.IsRevoked));
                Assert.All(await db.RefreshTokens.AsNoTracking().Where(t => t.FamilyId == familyB).ToListAsync(), t => Assert.False(t.IsRevoked));
            }
        }

        [Fact]
        public async Task Logout_ends_the_session()
        {
            var email = await CreateUserAsync();
            using var client = NewClient();
            await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, "/account/logout", new { })).StatusCode);

            var session = await GetJsonAsync(client, "/account/session");
            Assert.False(session.GetProperty("authenticated").GetBoolean());
        }

        [Fact]
        public async Task Logout_without_any_session_is_still_204()
        {
            using var client = NewClient();
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, "/account/logout", new { })).StatusCode);
        }

        // ------------------------------------------------------------------ helpers

        private HttpClient NewClient() => _app.CreateAccountApiClient(new Uri(AppFixture.ApiUrl));

        /// <summary>No cookie jar: the test sets the Cookie header itself.</summary>
        private HttpClient RawClient()
        {
            var client = _app.AccountApiServer.CreateClient();
            client.BaseAddress = new Uri(AppFixture.ApiUrl);
            return client;
        }

        private IReadOnlyList<CapturingLoggerProvider.Entry> AdminLockoutLogs(string userId) =>
            _app.AccountApiLogs.Entries
                .Where(e => e.EventId.Id == AccountLockoutAlerts.AdminAccountLockedOutEvent.Id
                            && e.State.TryGetValue("UserId", out var id) && Equals(id?.ToString(), userId))
                .ToList();

        private async Task<string> CreateUserAsync(bool emailConfirmed = true, string? role = null)
        {
            var email = $"signin-{Guid.NewGuid():N}@test.local";
            using var scope = _app.AccountApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = emailConfirmed };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            if (role != null) Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            return email;
        }

        private async Task<(string Email, string Key, string[] RecoveryCodes)> CreateTwoFactorUserAsync(string? role = null)
        {
            var email = await CreateUserAsync(role: role);
            using var scope = _app.AccountApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            var key = (await users.GetAuthenticatorKeyAsync(user))!;
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToArray();
            return (email, key, codes);
        }

        private async Task<string> UserIdAsync(string email)
        {
            using var scope = _app.AccountApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return (await users.FindByEmailAsync(email))!.Id;
        }

        private async Task<bool> IsLockedOutAsync(string email)
        {
            using var scope = _app.AccountApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return await users.IsLockedOutAsync((await users.FindByEmailAsync(email))!);
        }

        private async Task<(Guid FamilyId, string Token)> SeedRefreshFamilyAsync(string userId)
        {
            using var scope = _app.AccountApiServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var family = Guid.NewGuid();
            string? last = null;
            for (var i = 0; i < 2; i++)
            {
                last = $"signin-ltrt-{Guid.NewGuid():N}";
                db.RefreshTokens.Add(new RefreshTokenDAO
                {
                    Id = Guid.NewGuid(), Token = last, UserId = userId, CreatedAt = DateTime.UtcNow,
                    Expires = DateTime.UtcNow.AddHours(8), IsRevoked = false, FamilyId = family,
                });
            }
            await db.SaveChangesAsync();
            return (family, last!);
        }

        private async Task PasswordStepAsync(HttpClient client, string email)
        {
            var res = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false });
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("{\"status\":\"two_factor_required\"}", await res.Content.ReadAsStringAsync());
        }

        /// <summary>A 6-digit code that is neither the current nor an adjacent-step TOTP.</summary>
        private static string WrongCode(string key)
        {
            var current = Totp.Compute(key);
            return current == "000000" ? "111111" : "000000";
        }

        private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        private static HttpRequestMessage SpaRequest(HttpMethod method, string url, object? body)
        {
            var req = new HttpRequestMessage(method, url);
            if (body != null) req.Content = Json(body);
            req.Headers.Accept.ParseAdd("application/json");
            return AccountApiCsrf.AddSpaHeaders(req);
        }

        private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
            => client.SendAsync(SpaRequest(HttpMethod.Post, url, body));

        private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
        {
            var res = await client.SendAsync(SpaRequest(HttpMethod.Get, url, null));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        private static async Task<string?> CodeOf(HttpResponseMessage res)
            => JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString();

        /// <summary>
        /// Same status, same Content-Type and byte-equal bodies once the per-request <c>traceId</c> (which differs for
        /// ANY two requests, so it carries no account information) is blanked.
        /// </summary>
        private static async Task AssertSameProblem(HttpResponseMessage a, HttpResponseMessage b, HttpStatusCode status, string code)
        {
            Assert.Equal(status, a.StatusCode);
            Assert.Equal(status, b.StatusCode);
            Assert.Equal(a.Content.Headers.ContentType?.ToString(), b.Content.Headers.ContentType?.ToString());
            var bodyA = WithoutTraceId(await a.Content.ReadAsStringAsync());
            var bodyB = WithoutTraceId(await b.Content.ReadAsStringAsync());
            Assert.Equal(bodyA, bodyB);
            Assert.Contains($"\"code\":\"{code}\"", bodyA);
        }

        private static string WithoutTraceId(string body) => Regex.Replace(body, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"-\"");

        private static string? SetCookie(HttpResponseMessage res, string name)
            => res.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.LastOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal))
                : null;

        private static string[] Attributes(string setCookie)
            => setCookie.Split(';').Skip(1).Select(p => p.Trim().ToLowerInvariant()).ToArray();

        private static string CookieValue(string setCookie) => setCookie.Split(';')[0].Split('=', 2)[1];

        private static bool IsDeletion(string? setCookie)
            => setCookie != null && Attributes(setCookie).Any(a => a.StartsWith("expires=") && a.Contains("1970"));
    }
}
