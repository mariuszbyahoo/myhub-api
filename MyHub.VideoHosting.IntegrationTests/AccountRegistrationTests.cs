using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>KAN-236: the recorders behind <see cref="AppFixture.Registration"/>.</summary>
    public sealed class RegistrationRecorders
    {
        public RegistrationMailRecorder Mail { get; } = new();
        public RecordingStripeCustomerService Stripe { get; } = new();
    }

    /// <summary>
    /// KAN-236: an <see cref="IAccountEmailDispatcher"/> that runs each send INLINE against a recording
    /// <see cref="IEmailService"/>, so a test can assert "no mail" right after the response without polling.
    /// </summary>
    public sealed class RegistrationMailRecorder : IAccountEmailDispatcher, IEmailService
    {
        public sealed record Mail(string Purpose, string To, string? Link, string Message);

        private readonly ConcurrentQueue<Mail> _sent = new();
        private readonly AsyncLocal<string?> _purpose = new();

        public IReadOnlyList<Mail> To(string email)
            => _sent.Where(m => string.Equals(m.To, email, StringComparison.OrdinalIgnoreCase)).ToList();

        public async Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send)
        {
            _purpose.Value = purpose;
            await send(this);
        }

        private Task<bool> Record(string to, string? link, string message)
        {
            _sent.Enqueue(new Mail(_purpose.Value ?? "?", to, link, message));
            return Task.FromResult(true);
        }

        public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            => Record(recipientEmail, null, message);

        public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink)
            => Record(recipientEmail, accountActivationLink, introduction);

        public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink)
            => Record(recipientEmail, emailChangeLink, introduction);

        public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink)
            => Record(recipientEmail, resetPasswordLink, introduction);

        public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            => Record(recipientEmail, null, invoiceNo);
    }

    /// <summary>KAN-236: records <c>CreateStripeCustomer</c> instead of calling Stripe.</summary>
    public sealed class RecordingStripeCustomerService : IStripeCustomerService
    {
        private readonly ConcurrentQueue<(string UserId, string Email)> _calls = new();

        public IReadOnlyList<(string UserId, string Email)> CallsFor(string userId)
            => _calls.Where(c => string.Equals(c.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();

        public bool CreateStripeCustomer(string userId, string userEmail)
        {
            _calls.Enqueue((userId, userEmail));
            return true;
        }
    }

    /// <summary>
    /// KAN-236 (RR-API-15) acceptance through the real pipeline and a real Postgres (design razor-removal §2.10
    /// "Register / confirm / resend"): register → one activation mail → confirm → confirmed + Stripe customer; duplicate
    /// email → identical 202, "already registered" notice, no second account; disposable → 400; resend never
    /// enumerates; bad codes → 400; existing and non-existing emails get byte-equal responses. Every test owns its
    /// addresses (a GUID in the local part).
    /// </summary>
    [Collection("app")]
    public class AccountRegistrationTests
    {
        private const string Password = "Str0ng-Passw0rd!";
        private readonly AppFixture _app;

        public AccountRegistrationTests(AppFixture app) => _app = app;

        private static string NewEmail(string tag) => $"{tag}-{Guid.NewGuid():N}@example.com";

        private static HttpRequestMessage Post(string path, object body)
            => AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });

        private async Task<HttpResponseMessage> Send(string path, object body)
        {
            using var client = _app.CreateRegistrationApiClient();
            return await client.SendAsync(Post(path, body));
        }

        private Task<HttpResponseMessage> Register(string email, string password = Password)
            => Send("/account/register", new { email, password });

        private async Task<int> AccountsWith(string email)
        {
            using var scope = _app.RegistrationApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var normalized = users.NormalizeEmail(email);
            return await users.Users.CountAsync(u => u.NormalizedEmail == normalized);
        }

        private async Task<MyHubUser?> Find(string email)
        {
            using var scope = _app.RegistrationApiServices.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>().FindByEmailAsync(email);
        }

        private async Task SeedAccount(string email, bool confirmed)
        {
            using var scope = _app.RegistrationApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            Assert.True((await users.CreateAsync(new MyHubUser { UserName = email, Email = email, EmailConfirmed = confirmed }, Password)).Succeeded);
        }

        private static async Task AssertCheckEmail(HttpResponseMessage res)
        {
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            Assert.Equal("{\"status\":\"check_email\"}", await res.Content.ReadAsStringAsync());
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        }

        private static async Task<JsonElement> AssertProblem(HttpResponseMessage res, HttpStatusCode status, string code)
        {
            Assert.Equal(status, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(code, body.GetProperty("code").GetString());
            return body;
        }

        private static (string UserId, string Code) ParseLink(string link)
        {
            var query = QueryHelpers.ParseQuery(new Uri(link).Query);
            return (query["userId"].ToString(), query["code"].ToString());
        }

        // ---------------- register ----------------

        [Fact]
        public async Task Register_202_one_activation_mail_then_confirm_confirms_and_creates_the_stripe_customer()
        {
            var email = NewEmail("reg");

            await AssertCheckEmail(await Register(email));

            var user = await Find(email);
            Assert.NotNull(user);
            Assert.False(user!.EmailConfirmed);
            var mail = Assert.Single(_app.Registration.Mail.To(email));
            Assert.Equal("account-activation", mail.Purpose);
            var (userId, code) = ParseLink(mail.Link!);
            Assert.Equal(user.Id, userId);

            using (var scope = _app.RegistrationApiServices.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                Assert.True(await users.IsInRoleAsync((await users.FindByIdAsync(userId))!, "nonsubscriber"));
            }

            var confirm = await Send("/account/confirm-email", new { userId, code });
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
            Assert.Equal("{\"status\":\"confirmed\"}", await confirm.Content.ReadAsStringAsync());
            Assert.True((await Find(email))!.EmailConfirmed);
            Assert.Single(_app.Registration.Stripe.CallsFor(userId));

            // Idempotent: the same link again is 200 and does not create a second Stripe customer.
            var again = await Send("/account/confirm-email", new { userId, code });
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.Single(_app.Registration.Stripe.CallsFor(userId));
        }

        [Fact]
        public async Task Duplicate_email_is_a_byte_equal_202_with_an_already_registered_notice_and_no_second_account()
        {
            var taken = NewEmail("taken");
            await SeedAccount(taken, confirmed: true);
            var free = NewEmail("free");

            var forExisting = await Register(taken);
            var forNew = await Register(free);

            Assert.Equal(forNew.StatusCode, forExisting.StatusCode);
            Assert.Equal(await forNew.Content.ReadAsByteArrayAsync(), await forExisting.Content.ReadAsByteArrayAsync());
            Assert.Equal(forNew.Content.Headers.ContentType?.ToString(), forExisting.Content.Headers.ContentType?.ToString());
            await AssertCheckEmail(forExisting);

            Assert.Equal(1, await AccountsWith(taken));
            var notice = Assert.Single(_app.Registration.Mail.To(taken));
            Assert.Equal("already-registered", notice.Purpose);
            Assert.Null(notice.Link);
        }

        [Theory]
        [InlineData("user-{0}@mailinator.com")]
        [InlineData("user-{0}@MAILINATOR.COM")]
        [InlineData("user-{0}@inbox.mailinator.com")]
        public async Task Disposable_domain_is_400_disposable_email_and_nothing_is_created(string template)
        {
            var email = string.Format(template, Guid.NewGuid().ToString("N"));

            await AssertProblem(await Register(email), HttpStatusCode.BadRequest, AccountErrorCodes.DisposableEmail);

            Assert.Equal(0, await AccountsWith(email));
            Assert.Empty(_app.Registration.Mail.To(email));
        }

        [Fact]
        public async Task Weak_password_is_400_validation_failed_with_identity_codes_for_new_and_existing_email_alike()
        {
            var taken = NewEmail("weak-taken");
            await SeedAccount(taken, confirmed: true);

            var existing = await AssertProblem(await Register(taken, "a"), HttpStatusCode.BadRequest, AccountErrorCodes.ValidationFailed);
            var fresh = await AssertProblem(await Register(NewEmail("weak-new"), "a"), HttpStatusCode.BadRequest, AccountErrorCodes.ValidationFailed);

            Assert.Contains("PasswordTooShort", existing.GetProperty("errors").GetProperty("password").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(existing.GetProperty("errors").GetRawText(), fresh.GetProperty("errors").GetRawText());
            Assert.Empty(_app.Registration.Mail.To(taken));
        }

        [Fact]
        public async Task Malformed_email_is_400_validation_failed()
        {
            await AssertProblem(await Register("not-an-email"), HttpStatusCode.BadRequest, AccountErrorCodes.ValidationFailed);
        }

        [Fact]
        public async Task Register_without_csrf_headers_is_403()
        {
            using var client = _app.CreateRegistrationApiClient();
            var req = new HttpRequestMessage(HttpMethod.Post, "/account/register")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email = NewEmail("csrf"), password = Password }), Encoding.UTF8, "application/json"),
            };
            await AssertProblem(await client.SendAsync(req), HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
        }

        // ---------------- confirm-email ----------------

        [Fact]
        public async Task Bad_or_malformed_code_and_unknown_user_are_400_invalid_or_expired_link()
        {
            var email = NewEmail("badcode");
            await SeedAccount(email, confirmed: false);
            var userId = (await Find(email))!.Id;
            var wrongCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("not-a-real-token"));

            await AssertProblem(await Send("/account/confirm-email", new { userId, code = wrongCode }),
                HttpStatusCode.BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
            await AssertProblem(await Send("/account/confirm-email", new { userId, code = "%%%" }),
                HttpStatusCode.BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
            await AssertProblem(await Send("/account/confirm-email", new { userId = Guid.NewGuid().ToString(), code = wrongCode }),
                HttpStatusCode.BadRequest, AccountErrorCodes.InvalidOrExpiredLink);

            Assert.False((await Find(email))!.EmailConfirmed);
            Assert.Empty(_app.Registration.Stripe.CallsFor(userId));
        }

        // ---------------- resend-confirmation ----------------

        [Fact]
        public async Task Resend_is_byte_equal_202_for_unknown_confirmed_and_unconfirmed_and_mails_only_the_unconfirmed()
        {
            var unknown = NewEmail("resend-unknown");
            var confirmed = NewEmail("resend-confirmed");
            var pending = NewEmail("resend-pending");
            await SeedAccount(confirmed, confirmed: true);
            await SeedAccount(pending, confirmed: false);

            var bodies = new List<byte[]>();
            foreach (var email in new[] { unknown, confirmed, pending })
            {
                var res = await Send("/account/resend-confirmation", new { email });
                await AssertCheckEmail(res);
                bodies.Add(await res.Content.ReadAsByteArrayAsync());
            }
            Assert.All(bodies, b => Assert.Equal(bodies[0], b));

            Assert.Empty(_app.Registration.Mail.To(unknown));
            Assert.Empty(_app.Registration.Mail.To(confirmed));
            var mail = Assert.Single(_app.Registration.Mail.To(pending));

            var (userId, code) = ParseLink(mail.Link!);
            Assert.Equal(HttpStatusCode.OK, (await Send("/account/confirm-email", new { userId, code })).StatusCode);
            Assert.True((await Find(pending))!.EmailConfirmed);
        }
    }
}
