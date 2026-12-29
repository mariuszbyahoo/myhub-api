using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-237: an <see cref="IAccountEmailDispatcher"/> that runs each send INLINE against a recording
    /// <see cref="IEmailService"/>, so a test can assert "no mail" right after the response without polling.
    /// </summary>
    public sealed class PasswordResetMailRecorder : IAccountEmailDispatcher, IEmailService
    {
        public sealed record Mail(string Purpose, string To, string? Link, string? Subject = null);

        private readonly ConcurrentQueue<Mail> _sent = new();
        private readonly AsyncLocal<string?> _purpose = new();

        public IReadOnlyList<Mail> To(string email)
            => _sent.Where(m => string.Equals(m.To, email, StringComparison.OrdinalIgnoreCase)).ToList();

        public async Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send)
        {
            _purpose.Value = purpose;
            await send(this);
        }

        private Task<bool> Record(string to, string? link, string? subject = null)
        {
            _sent.Enqueue(new Mail(_purpose.Value ?? "?", to, link, subject));
            return Task.FromResult(true);
        }

        public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            => Record(recipientEmail, null);

        public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink)
            => Record(recipientEmail, accountActivationLink);

        public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink)
            => Record(recipientEmail, emailChangeLink);

        public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink)
            => Record(recipientEmail, resetPasswordLink, subject);

        public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            => Record(recipientEmail, null);
    }

    /// <summary>
    /// KAN-237 (RR-API-16) acceptance through the real pipeline and a real Postgres (design razor-removal §2.10
    /// "Forgot / reset"): forgot → 202 + one mail with an SPA link; unknown / unconfirmed → identical 202, no mail;
    /// reset → 204, old password fails, new one works, every refresh-token family revoked (rejected by
    /// <c>/auth/token</c>), lockout cleared; reused / expired / malformed code and unknown email → 400
    /// <c>invalid_or_expired_link</c>. Every test owns its addresses (a GUID in the local part).
    /// </summary>
    [Collection("app")]
    public class AccountPasswordResetTests
    {
        private const string OldPassword = "Str0ng-Passw0rd!";
        private const string NewPassword = "N3w-Str0ng-Passw0rd!";
        private readonly AppFixture _app;

        public AccountPasswordResetTests(AppFixture app) => _app = app;

        private static string NewEmail(string tag) => $"{tag}-{Guid.NewGuid():N}@example.com";

        private async Task<HttpResponseMessage> Send(string path, object body)
        {
            using var client = _app.CreatePasswordResetApiClient();
            var request = AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
            return await client.SendAsync(request);
        }

        private Task<HttpResponseMessage> Forgot(string email) => Send("/account/forgot-password", new { email });

        private Task<HttpResponseMessage> Reset(string email, string code, string password = NewPassword)
            => Send("/account/reset-password", new { email, code, password });

        private async Task<MyHubUser> SeedAccount(string email, bool confirmed = true)
        {
            using var scope = _app.PasswordResetApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = confirmed };
            Assert.True((await users.CreateAsync(user, OldPassword)).Succeeded);
            return user;
        }

        private async Task<MyHubUser> Load(string email)
        {
            using var scope = _app.PasswordResetApiServices.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>().FindByEmailAsync(email))!;
        }

        private async Task<bool> PasswordWorks(string email, string password)
        {
            using var scope = _app.PasswordResetApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return await users.CheckPasswordAsync((await users.FindByEmailAsync(email))!, password);
        }

        private async Task<string> IssueRefreshToken(string userId)
        {
            using var scope = _app.PasswordResetApiServices.CreateScope();
            var rt = await scope.ServiceProvider.GetRequiredService<IRefreshTokenService>().GetNewRefreshToken(Guid.Parse(userId));
            return rt.Token;
        }

        // The refresh grant validates client_id first; seed the SPA client exactly as OAuthFlowTests does
        // (whichever test runs first creates it), so a 400 below can only come from the token itself.
        private async Task EnsureClientSeeded()
        {
            var clientId = Guid.Parse(AppFixture.ClientId);
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.OAuthClients.AnyAsync(c => c.Id == clientId)) return;
            db.OAuthClients.Add(new OAuthClient
            {
                Id = clientId,
                ClientSecret = "integration-secret",
                RedirectUri = "https://spa.test.local/sign-in-landing",
                AllowedScopes = new List<AllowedScope>
                {
                    new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = clientId }
                }
            });
            await db.SaveChangesAsync();
        }

        private async Task<HttpResponseMessage> RefreshWith(string ltrt)
        {
            await EnsureClientSeeded();
            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = AppFixture.ClientId,
                }),
            };
            req.Headers.Add("Cookie", $"ltrt={ltrt}");
            return await _app.Client.SendAsync(req);
        }

        /// <summary>The <c>code</c> query value of the reset link mailed to <paramref name="email"/> (exactly one mail).</summary>
        private string MailedCode(string email)
        {
            var mail = Assert.Single(_app.PasswordResetMail.To(email));
            Assert.Equal("password-reset", mail.Purpose);
            var prefix = AppFixture.SpaBase + "/account/reset-password?code=";
            Assert.StartsWith(prefix, mail.Link);
            return Uri.UnescapeDataString(mail.Link!.Substring(prefix.Length));
        }

        private async Task<string> RequestCode(string email)
        {
            await AssertCheckEmail(await Forgot(email));
            return MailedCode(email);
        }

        private static async Task AssertCheckEmail(HttpResponseMessage res)
        {
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            Assert.Equal("{\"status\":\"check_email\"}", await res.Content.ReadAsStringAsync());
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        }

        private static async Task AssertProblem(HttpResponseMessage res, string code)
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
        }

        // ------------------------------- forgot-password -------------------------------

        [Fact]
        public async Task Forgot_for_a_confirmed_account_is_202_and_mails_one_spa_reset_link()
        {
            var email = NewEmail("fp-ok");
            await SeedAccount(email);

            await AssertCheckEmail(await Forgot(email));

            var code = MailedCode(email);
            Assert.False(string.IsNullOrWhiteSpace(code));
        }

        [Fact]
        public async Task Forgot_for_an_unknown_or_unconfirmed_email_is_the_same_202_and_sends_nothing()
        {
            var confirmed = NewEmail("fp-confirmed");
            var unconfirmed = NewEmail("fp-unconfirmed");
            var unknown = NewEmail("fp-unknown");
            await SeedAccount(confirmed);
            await SeedAccount(unconfirmed, confirmed: false);

            var bodies = new List<string>();
            foreach (var email in new[] { confirmed, unconfirmed, unknown })
            {
                var res = await Forgot(email);
                await AssertCheckEmail(res);
                bodies.Add(await res.Content.ReadAsStringAsync());
            }

            Assert.Single(bodies.Distinct());
            Assert.Single(_app.PasswordResetMail.To(confirmed));
            Assert.Empty(_app.PasswordResetMail.To(unconfirmed));
            Assert.Empty(_app.PasswordResetMail.To(unknown));
        }

        [Fact]
        public async Task Forgot_with_a_malformed_email_is_400_validation_failed()
        {
            await AssertProblem(await Forgot("not-an-email"), AccountErrorCodes.ValidationFailed);
        }

        // ------------------------------- reset-password -------------------------------

        [Fact]
        public async Task Reset_is_204_old_password_fails_new_works_all_refresh_families_revoked_and_lockout_cleared()
        {
            var email = NewEmail("rp-ok");
            var user = await SeedAccount(email);
            var bystander = await SeedAccount(NewEmail("rp-bystander"));

            // Two devices = two refresh-token families, plus an unrelated user's session that must survive.
            var deviceA = await IssueRefreshToken(user.Id);
            var deviceB = await IssueRefreshToken(user.Id);
            var other = await IssueRefreshToken(bystander.Id);

            // Lock the account out (as a password-guessing attack would) with some failures on record.
            using (var scope = _app.PasswordResetApiServices.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var u = (await users.FindByEmailAsync(email))!;
                Assert.True((await users.SetLockoutEnabledAsync(u, true)).Succeeded);
                Assert.True((await users.AccessFailedAsync(u)).Succeeded);
                Assert.True((await users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
                Assert.True(await users.IsLockedOutAsync(u));
            }

            var code = await RequestCode(email);
            var stampBefore = (await Load(email)).SecurityStamp;

            var res = await Reset(email, code);

            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
            Assert.False(await PasswordWorks(email, OldPassword));
            Assert.True(await PasswordWorks(email, NewPassword));

            var after = await Load(email);
            Assert.NotEqual(stampBefore, after.SecurityStamp);
            Assert.Null(after.LockoutEnd);
            Assert.Equal(0, after.AccessFailedCount);

            using (var scope = _app.PasswordResetApiServices.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rows = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == user.Id).ToListAsync();
                Assert.Equal(2, rows.Select(r => r.FamilyId).Distinct().Count());
                Assert.All(rows, r => Assert.True(r.IsRevoked));
            }

            // Positive control first: the grant works for a live token, so the 400s below are about the tokens.
            Assert.Equal(HttpStatusCode.OK, (await RefreshWith(other)).StatusCode);
            foreach (var revoked in new[] { deviceA, deviceB })
            {
                var refresh = await RefreshWith(revoked);
                Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
                Assert.Contains("invalid_grant", await refresh.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task Reset_with_a_reused_code_is_400_invalid_or_expired_link()
        {
            var email = NewEmail("rp-reuse");
            await SeedAccount(email);
            var code = await RequestCode(email);

            Assert.Equal(HttpStatusCode.NoContent, (await Reset(email, code)).StatusCode);

            await AssertProblem(await Reset(email, code, "An0ther-Passw0rd!"), AccountErrorCodes.InvalidOrExpiredLink);
            Assert.True(await PasswordWorks(email, NewPassword));
        }

        [Fact]
        public async Task Reset_with_an_expired_code_is_400_invalid_or_expired_link()
        {
            var email = NewEmail("rp-expired");
            var user = await SeedAccount(email);

            var lifespan = _app.PasswordResetApiServices
                .GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan;
            var expired = await ForgeResetCode(user, DateTimeOffset.UtcNow - lifespan - TimeSpan.FromMinutes(5));

            await AssertProblem(await Reset(email, expired), AccountErrorCodes.InvalidOrExpiredLink);
            Assert.True(await PasswordWorks(email, OldPassword));

            // Positive control: the same forging, with a current creation time, IS accepted. This proves the 400
            // above came from the expiry and not from a malformed forgery.
            var fresh = await ForgeResetCode(user, DateTimeOffset.UtcNow);
            Assert.Equal(HttpStatusCode.NoContent, (await Reset(email, fresh)).StatusCode);
        }

        [Fact]
        public async Task Reset_for_an_unknown_email_is_the_same_400_as_a_wrong_code()
        {
            var email = NewEmail("rp-known");
            await SeedAccount(email);
            var code = await RequestCode(email);

            await AssertProblem(await Reset(NewEmail("rp-unknown"), code), AccountErrorCodes.InvalidOrExpiredLink);
            await AssertProblem(await Reset(email, WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("wrong"))),
                AccountErrorCodes.InvalidOrExpiredLink);
            await AssertProblem(await Reset(email, "!!not base64url!!"), AccountErrorCodes.InvalidOrExpiredLink);
            Assert.True(await PasswordWorks(email, OldPassword));
        }

        [Fact]
        public async Task Reset_with_a_weak_password_is_validation_failed_only_for_a_valid_code()
        {
            var email = NewEmail("rp-weak");
            await SeedAccount(email);
            var code = await RequestCode(email);

            // A wrong code never reaches the password policy, so the policy cannot be used to probe accounts.
            await AssertProblem(await Reset(email, WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("wrong")), "weak"),
                AccountErrorCodes.InvalidOrExpiredLink);

            var res = await Reset(email, code, "weak");
            await AssertProblem(res, AccountErrorCodes.ValidationFailed);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("errors").GetProperty("password").GetArrayLength() > 0);
            Assert.True(await PasswordWorks(email, OldPassword));

            // The code is still good after a policy failure.
            Assert.Equal(HttpStatusCode.NoContent, (await Reset(email, code)).StatusCode);
        }

        [Fact]
        public async Task Reset_with_missing_fields_is_400_validation_failed()
        {
            await AssertProblem(await Send("/account/reset-password", new { email = NewEmail("rp-missing") }),
                AccountErrorCodes.ValidationFailed);
        }

        /// <summary>
        /// A reset code in the exact format of Identity's <see cref="DataProtectorTokenProvider{TUser}"/>
        /// (creation time, user id, purpose, security stamp; protected; base64; then base64url as in the mailed link),
        /// with a chosen creation time. Used only to produce an expired code without waiting a day.
        /// </summary>
        private async Task<string> ForgeResetCode(MyHubUser seeded, DateTimeOffset createdAt)
        {
            var services = _app.PasswordResetApiServices;
            var options = services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value;
            var protector = services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(options.Name ?? "DataProtectorTokenProvider");
            var user = await Load(seeded.Email!);

            using var ms = new MemoryStream();
            using (var writer = new BinaryWriter(ms, new UTF8Encoding(false, true), leaveOpen: true))
            {
                writer.Write(createdAt.UtcTicks);
                writer.Write(user.Id);
                writer.Write(UserManager<MyHubUser>.ResetPasswordTokenPurpose);
                writer.Write(user.SecurityStamp ?? string.Empty);
            }
            var token = Convert.ToBase64String(protector.Protect(ms.ToArray()));
            return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        }
    }
}
