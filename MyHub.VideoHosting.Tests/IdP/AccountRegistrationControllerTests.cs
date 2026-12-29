using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-236 (RR-API-15, design razor-removal §2.10 "Register / confirm / resend"): the JSON registration endpoints at
    // the handler level, with in-memory fakes for the user store, the mail seam and Stripe. The HTTP-level contract
    // (routing, CSRF, byte-equal wire bodies against a real database) is pinned in IntegrationTests/AccountRegistrationTests.
    public class AccountRegistrationControllerTests
    {
        private const string GoodPassword = "a-Good-passw0rd";
        // AccountLinkBuilderTests.Builder's SPA origin.
        private const string SpaBase = "https://acme.example.com";

        // ---------------- register: new email ----------------

        [Fact]
        public async Task New_email_is_202_check_email_creates_one_account_and_sends_one_activation_mail_with_an_spa_link()
        {
            var h = new Harness();

            var result = await h.Controller.Register(new("founder@example.com", GoodPassword, null));

            AssertCheckEmail(result);
            var user = Assert.Single(h.Users.All);
            Assert.Equal("founder@example.com", user.UserEmail);
            Assert.Equal(new[] { "nonsubscriber" }, h.Users.RolesOf(user));

            var mail = Assert.Single(h.Mail.Sent);
            Assert.Equal("account-activation", mail.Purpose);
            Assert.Equal("founder@example.com", mail.To);
            Assert.StartsWith(SpaBase + "/account/confirm-email?userId=" + user.Id, mail.Link);
            Assert.Contains("&code=", mail.Link);
        }

        [Fact]
        public async Task The_emailed_link_confirms_the_account_and_creates_the_stripe_customer()
        {
            var h = new Harness();
            await h.Controller.Register(new("viewer@example.com", GoodPassword, null));
            var (userId, code) = ParseLink(Assert.Single(h.Mail.Sent).Link!);

            var result = await h.Controller.ConfirmEmail(new(userId, code));

            AssertStatus(result, StatusCodes.Status200OK, "confirmed");
            Assert.True(h.Users.All.Single().IsActive);
            Assert.Equal(new[] { (userId, "viewer@example.com") }, h.Stripe.Calls);
        }

        [Fact]
        public async Task Email_is_trimmed_before_it_is_stored_and_mailed()
        {
            var h = new Harness();
            await h.Controller.Register(new("  spaced@example.com ", GoodPassword, null));

            Assert.Equal("spaced@example.com", h.Users.All.Single().UserEmail);
            Assert.Equal("spaced@example.com", h.Mail.Sent.Single().To);
        }

        // ---------------- register: existing email (no enumeration) ----------------

        [Fact]
        public async Task Existing_email_gets_an_identical_202_an_already_registered_notice_and_no_second_account()
        {
            var h = new Harness();
            h.Users.Seed("taken@example.com", confirmed: true);

            var forExisting = await h.Controller.Register(new("taken@example.com", GoodPassword, null));
            var forNew = await h.Controller.Register(new("free@example.com", GoodPassword, null));

            Assert.Equal(Wire(forNew), Wire(forExisting));
            Assert.Equal(StatusOf(forNew), StatusOf(forExisting));
            Assert.Equal(1, h.Users.All.Count(u => u.UserEmail == "taken@example.com"));
            Assert.Equal(1, h.Users.CreateCalls.Count(e => e == "free@example.com"));
            Assert.DoesNotContain("taken@example.com", h.Users.CreateCalls);

            var notice = Assert.Single(h.Mail.Sent, m => m.To == "taken@example.com");
            Assert.Equal("already-registered", notice.Purpose);
            Assert.Null(notice.Link);
            Assert.Contains("no new account was created", notice.Message);
        }

        [Fact]
        public async Task Existing_unconfirmed_email_also_gets_the_notice_not_a_new_activation_link()
        {
            var h = new Harness();
            h.Users.Seed("pending@example.com", confirmed: false);

            AssertCheckEmail(await h.Controller.Register(new("pending@example.com", GoodPassword, null)));

            Assert.Equal("already-registered", Assert.Single(h.Mail.Sent).Purpose);
        }

        [Fact]
        public async Task A_lost_creation_race_is_the_same_202()
        {
            var h = new Harness();
            h.Users.CreateResult = IdentityResult.Failed(new IdentityErrorDescriber().DuplicateUserName("raced@example.com"));

            AssertCheckEmail(await h.Controller.Register(new("raced@example.com", GoodPassword, null)));
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task Identity_user_validation_failure_is_400_validation_failed_on_the_email_field()
        {
            var h = new Harness();
            h.Users.CreateResult = IdentityResult.Failed(new IdentityErrorDescriber().InvalidUserName("x"));

            var problem = AssertProblem(await h.Controller.Register(new("odd@example.com", GoodPassword, null)),
                StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed);
            Assert.Equal(new[] { "InvalidUserName" }, Errors(problem)["email"]);
            Assert.Empty(h.Mail.Sent);
        }

        // ---------------- register: password policy ----------------

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Password_policy_failure_is_400_validation_failed_whether_or_not_the_email_exists(bool emailExists)
        {
            var h = new Harness();
            if (emailExists) h.Users.Seed("someone@example.com", confirmed: true);
            h.Users.PasswordErrors = new[]
            {
                new IdentityError { Code = "PasswordTooShort", Description = "too short" },
                new IdentityError { Code = "PasswordRequiresDigit", Description = "digit" },
            };

            var problem = AssertProblem(await h.Controller.Register(new("someone@example.com", "x", null)),
                StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed);

            Assert.Equal(new[] { "PasswordTooShort", "PasswordRequiresDigit" }, Errors(problem)["password"]);
            Assert.Empty(h.Mail.Sent);
            Assert.Empty(h.Users.CreateCalls);
        }

        // ---------------- register: disposable domains (port of RegisterPageDisposableEmailTests) ----------------

        [Theory]
        [InlineData("user@mailinator.com")]
        [InlineData("user@niepodam.pl")]
        [InlineData("user@MAILINATOR.COM")]
        [InlineData("user@Mailinator.Com")]
        [InlineData("  user@mailinator.com  ")]
        [InlineData("user@mailinator.com.")]
        [InlineData("user@inbox.mailinator.com")]
        public async Task Disposable_domain_is_400_disposable_email_and_nothing_is_created_or_sent(string address)
        {
            var h = new Harness();

            var problem = AssertProblem(await h.Controller.Register(new(address, GoodPassword, null)),
                StatusCodes.Status400BadRequest, AccountErrorCodes.DisposableEmail);

            Assert.Equal(DisposableEmailDomainBlocklist.RejectionMessage, problem.Title);
            Assert.Equal(new[] { AccountErrorCodes.DisposableEmail }, Errors(problem)["email"]);
            Assert.Empty(h.Users.CreateCalls);
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task Disposable_check_does_not_depend_on_the_account_existing()
        {
            // A legacy account on a now-blocklisted domain (KAN-90 AC #5): registering it again is the same 400 as for a
            // fresh address on that domain, so the 400 reveals nothing about the account.
            var h = new Harness();
            h.Users.Seed("legacy@mailinator.com", confirmed: true);

            var existing = await h.Controller.Register(new("legacy@mailinator.com", GoodPassword, null));
            var fresh = await h.Controller.Register(new("fresh@mailinator.com", GoodPassword, null));

            AssertProblem(existing, StatusCodes.Status400BadRequest, AccountErrorCodes.DisposableEmail);
            AssertProblem(fresh, StatusCodes.Status400BadRequest, AccountErrorCodes.DisposableEmail);
            Assert.Empty(h.Mail.Sent);
        }

        [Theory]
        [InlineData("user@gmail.com")]
        [InlineData("biuro@some-business.com.pl")]
        public async Task Ordinary_domains_reach_account_creation(string address)
        {
            var h = new Harness();
            AssertCheckEmail(await h.Controller.Register(new(address, GoodPassword, null)));
            Assert.Equal(new[] { address }, h.Users.CreateCalls);
        }

        // ---------------- register: rate limit ----------------

        [Fact]
        public async Task Per_email_limit_is_429_for_existing_and_new_email_alike()
        {
            var h = new Harness(registerPerEmailLimit: 1);
            h.Users.Seed("taken@example.com", confirmed: true);

            await h.Controller.Register(new("taken@example.com", GoodPassword, null));
            await h.Controller.Register(new("free@example.com", GoodPassword, null));

            Assert.IsNotType<ObjectResult>(await h.Controller.Register(new("taken@example.com", GoodPassword, null)));
            Assert.IsNotType<ObjectResult>(await h.Controller.Register(new("free@example.com", GoodPassword, null)));
            Assert.Equal(2, h.Mail.Sent.Count);
        }

        // ---------------- confirm-email ----------------

        [Fact]
        public async Task Confirming_twice_is_200_both_times_and_creates_the_stripe_customer_once()
        {
            var h = new Harness();
            var user = h.Users.Seed("twice@example.com", confirmed: false);
            var code = Encode(h.Users.TokenFor(user));

            AssertStatus(await h.Controller.ConfirmEmail(new(user.Id.ToString(), code)), StatusCodes.Status200OK, "confirmed");
            AssertStatus(await h.Controller.ConfirmEmail(new(user.Id.ToString(), code)), StatusCodes.Status200OK, "confirmed");

            Assert.Single(h.Stripe.Calls);
        }

        [Fact]
        public async Task A_stripe_failure_never_turns_a_confirmation_into_an_error()
        {
            var h = new Harness();
            h.Stripe.Throw = true;
            var user = h.Users.Seed("stripe-down@example.com", confirmed: false);

            AssertStatus(await h.Controller.ConfirmEmail(new(user.Id.ToString(), Encode(h.Users.TokenFor(user)))),
                StatusCodes.Status200OK, "confirmed");
            Assert.True(user.IsActive);
        }

        [Theory]
        [InlineData("wrong-token")]
        [InlineData("expired")]
        public async Task Wrong_or_expired_code_is_400_invalid_or_expired_link(string token)
        {
            var h = new Harness();
            var user = h.Users.Seed("bad-code@example.com", confirmed: false);

            AssertProblem(await h.Controller.ConfirmEmail(new(user.Id.ToString(), Encode(token))),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
            Assert.False(user.IsActive);
            Assert.Empty(h.Stripe.Calls);
        }

        [Fact]
        public async Task Malformed_code_is_400_invalid_or_expired_link()
        {
            var h = new Harness();
            var user = h.Users.Seed("malformed@example.com", confirmed: false);

            AssertProblem(await h.Controller.ConfirmEmail(new(user.Id.ToString(), "%%%not-base64url%%%")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
        }

        [Theory]
        [InlineData("00000000-0000-0000-0000-00000000dead")]
        [InlineData("not-a-guid")]
        public async Task Unknown_user_is_the_same_400(string userId)
        {
            var h = new Harness();
            AssertProblem(await h.Controller.ConfirmEmail(new(userId, Encode("whatever"))),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
        }

        // ---------------- resend-confirmation ----------------

        [Fact]
        public async Task Resend_for_an_unknown_email_is_202_and_sends_nothing()
        {
            var h = new Harness();
            AssertCheckEmail(await h.Controller.ResendConfirmation(new("nobody@example.com")));
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task Resend_for_a_confirmed_account_is_202_and_sends_nothing()
        {
            var h = new Harness();
            h.Users.Seed("done@example.com", confirmed: true);
            AssertCheckEmail(await h.Controller.ResendConfirmation(new("done@example.com")));
            Assert.Empty(h.Mail.Sent);
        }

        [Fact]
        public async Task Resend_for_an_unconfirmed_account_sends_one_activation_mail_and_answers_identically()
        {
            var h = new Harness();
            var user = h.Users.Seed("pending@example.com", confirmed: false);

            var forUnknown = await h.Controller.ResendConfirmation(new("nobody@example.com"));
            var forPending = await h.Controller.ResendConfirmation(new("pending@example.com"));

            Assert.Equal(Wire(forUnknown), Wire(forPending));
            var mail = Assert.Single(h.Mail.Sent);
            Assert.Equal("account-activation", mail.Purpose);
            Assert.Equal("pending@example.com", mail.To);
            var (userId, code) = ParseLink(mail.Link!);
            Assert.Equal(user.Id.ToString(), userId);
            AssertStatus(await h.Controller.ConfirmEmail(new(userId, code)), StatusCodes.Status200OK, "confirmed");
        }

        [Fact]
        public async Task Resend_trims_and_matches_the_email_case_insensitively()
        {
            var h = new Harness();
            h.Users.Seed("Pending@Example.com", confirmed: false);

            AssertCheckEmail(await h.Controller.ResendConfirmation(new("  pending@example.COM ")));

            Assert.Equal("Pending@Example.com", Assert.Single(h.Mail.Sent).To);
        }

        [Fact]
        public async Task Resend_at_the_per_email_limit_is_429_for_unknown_and_pending_email_alike()
        {
            var h = new Harness(emailPerEmailLimit: 1);
            h.Users.Seed("pending@example.com", confirmed: false);

            AssertCheckEmail(await h.Controller.ResendConfirmation(new("pending@example.com")));
            AssertCheckEmail(await h.Controller.ResendConfirmation(new("nobody@example.com")));

            Assert.IsNotAssignableFrom<ObjectResult>(await h.Controller.ResendConfirmation(new("pending@example.com")));
            Assert.IsNotAssignableFrom<ObjectResult>(await h.Controller.ResendConfirmation(new("nobody@example.com")));
            Assert.Single(h.Mail.Sent);
        }

        // ---------------- mail failures ----------------

        [Fact]
        public async Task A_mail_send_failure_is_still_202_and_the_account_stays()
        {
            var h = new Harness();
            h.Mail.SendResult = false;

            AssertCheckEmail(await h.Controller.Register(new("smtp-down@example.com", GoodPassword, null)));
            Assert.Single(h.Users.All);
        }

        [Fact]
        public async Task Background_dispatcher_never_throws_and_logs_a_failed_or_throwing_send_as_an_error()
        {
            var logs = new ListLoggerProvider();
            var services = new ServiceCollection().AddLogging(b => b.AddProvider(logs));
            services.AddScoped<IEmailService>(_ => new RecordingEmailService());
            using var sp = services.BuildServiceProvider();
            var dispatcher = new BackgroundAccountEmailDispatcher(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<BackgroundAccountEmailDispatcher>>());

            await dispatcher.DispatchAsync("returns-false", _ => Task.FromResult(false));
            await dispatcher.DispatchAsync("throws", _ => throw new InvalidOperationException("smtp down"));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (logs.Errors.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Contains(logs.Errors, m => m.Contains("returns-false"));
            Assert.Contains(logs.Errors, m => m.Contains("throws"));
        }

        // ---------------- structure ----------------

        [Fact]
        public void The_blocklist_is_injected_only_into_the_registration_endpoint()
        {
            // KAN-90 gates NEW registrations only: an existing account on a blocklisted domain must still sign in.
            var takingBlocklist = typeof(AccountRegistrationController).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && t.GetConstructors()
                    .SelectMany(c => c.GetParameters())
                    .Any(p => p.ParameterType == typeof(DisposableEmailDomainBlocklist)))
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(new[] { nameof(AccountRegistrationController) }, takingBlocklist);
        }

        // ================= scaffolding =================

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private static int? StatusOf(IActionResult r) => Assert.IsAssignableFrom<ObjectResult>(r).StatusCode;

        private static string Wire(IActionResult r) => JsonSerializer.Serialize(Assert.IsAssignableFrom<ObjectResult>(r).Value, WebJson);

        private static void AssertCheckEmail(IActionResult result)
        {
            AssertStatus(result, StatusCodes.Status202Accepted, "check_email");
            Assert.Equal("{\"status\":\"check_email\"}", Wire(result));
        }

        private static void AssertStatus(IActionResult result, int status, string body)
        {
            var obj = Assert.IsAssignableFrom<ObjectResult>(result);
            Assert.Equal(status, obj.StatusCode);
            Assert.Equal(body, Assert.IsType<AccountRegistrationController.StatusResponse>(obj.Value).Status);
        }

        private static ProblemDetails AssertProblem(IActionResult result, int status, string code)
        {
            var obj = Assert.IsAssignableFrom<ObjectResult>(result);
            Assert.Equal(status, obj.StatusCode);
            var problem = Assert.IsAssignableFrom<ProblemDetails>(obj.Value);
            Assert.Equal(code, problem.Extensions[AccountProblems.CodeKey]);
            return problem;
        }

        private static IDictionary<string, string[]> Errors(ProblemDetails p)
            => Assert.IsAssignableFrom<IDictionary<string, string[]>>(p.Extensions[AccountProblems.ErrorsKey]);

        private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        private static (string UserId, string Code) ParseLink(string link)
        {
            var query = QueryHelpers.ParseQuery(new Uri(link).Query);
            return (query["userId"].ToString(), query["code"].ToString());
        }

        private sealed class Harness
        {
            public FakeUsers Users { get; } = new();
            public InlineDispatcher Mail { get; } = new();
            public FakeStripe Stripe { get; } = new();
            public AccountRegistrationController Controller { get; }

            public Harness(int registerPerEmailLimit = 100, int emailPerEmailLimit = 100)
            {
                var limits = new ConfigurationBuilder().AddInMemoryCollection(
                    RateLimitingExtensions.Defaults.Keys.ToDictionary(
                        k => $"{RateLimitingExtensions.SectionName}:{k}:PermitLimit",
                        k => (string?)(k == RateLimitingExtensions.AccountRegisterPerEmail ? registerPerEmailLimit
                            : k == RateLimitingExtensions.AccountEmailPerEmail ? emailPerEmailLimit : 100).ToString()))
                    .Build();
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WebsiteName"] = "MyHub",
                    ["ClientUrl"] = "https://example.test",
                }).Build();

                var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
                Controller = new AccountRegistrationController(
                    Users,
                    AccountLinkBuilderTests.Builder(),
                    Mail,
                    DisposableEmailDomainBlocklist.LoadEmbedded(),
                    Stripe,
                    new AccountKeyRateLimiter(RateLimitingExtensions.ReadSettings(limits)),
                    config,
                    NullLogger<AccountRegistrationController>.Instance)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } },
                };
            }
        }

        /// <summary>Runs every send immediately against a recorder, so tests see the mail synchronously.</summary>
        private sealed class InlineDispatcher : IAccountEmailDispatcher
        {
            public sealed record Mail(string Purpose, string To, string? Link, string Message);

            public List<Mail> Sent { get; } = new();
            public bool SendResult { get; set; } = true;

            public async Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send)
            {
                var recorder = new RecordingEmailService { Result = SendResult };
                await send(recorder);
                Sent.AddRange(recorder.Sent.Select(s => new Mail(purpose, s.To, s.Link, s.Message)));
            }
        }

        private sealed class RecordingEmailService : IEmailService
        {
            public bool Result { get; set; } = true;
            public List<(string To, string? Link, string Message)> Sent { get; } = new();

            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            {
                Sent.Add((recipientEmail, null, message));
                return Task.FromResult(Result);
            }

            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink)
            {
                Sent.Add((recipientEmail, accountActivationLink, introduction));
                return Task.FromResult(Result);
            }

            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => throw new NotImplementedException();
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => throw new NotImplementedException();
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null) => throw new NotImplementedException();
        }

        private sealed class FakeStripe : IStripeCustomerService
        {
            public List<(string UserId, string Email)> Calls { get; } = new();
            public bool Throw { get; set; }

            public bool CreateStripeCustomer(string userId, string userEmail)
            {
                Calls.Add((userId, userEmail));
                if (Throw) throw new InvalidOperationException("stripe down");
                return true;
            }
        }

        private sealed class ListLoggerProvider : ILoggerProvider
        {
            private readonly ConcurrentQueue<string> _errors = new();
            public IReadOnlyCollection<string> Errors => _errors.ToArray();
            public ILogger CreateLogger(string categoryName) => new Logger(_errors);
            public void Dispose() { }

            private sealed class Logger : ILogger
            {
                private readonly ConcurrentQueue<string> _errors;
                public Logger(ConcurrentQueue<string> errors) => _errors = errors;
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    if (logLevel >= LogLevel.Error) _errors.Enqueue(formatter(state, exception));
                }
            }
        }

        /// <summary>
        /// In-memory user store. Confirmation token = "token-{id}"; the literal "expired" is never valid (stands in for
        /// Identity's lifetime check).
        /// </summary>
        private sealed class FakeUsers : IMyHubUserManager
        {
            private readonly List<MyHubUserDto> _users = new();
            private readonly Dictionary<Guid, List<string>> _roles = new();

            public IReadOnlyList<MyHubUserDto> All => _users;
            public List<string> CreateCalls { get; } = new();
            public IdentityResult? CreateResult { get; set; }
            public IdentityError[] PasswordErrors { get; set; } = Array.Empty<IdentityError>();

            public MyHubUserDto Seed(string email, bool confirmed)
            {
                var user = new MyHubUserDto(Guid.NewGuid(), email, string.Empty, confirmed, string.Empty, DateTime.MinValue, DateTime.MinValue, null);
                _users.Add(user);
                return user;
            }

            public string TokenFor(MyHubUserDto user) => "token-" + user.Id;
            public IEnumerable<string> RolesOf(MyHubUserDto user) => _roles.TryGetValue(user.Id, out var r) ? r : Enumerable.Empty<string>();

            public Task<IdentityResult> ValidatePasswordAsync(string email, string password)
                => Task.FromResult(PasswordErrors.Length == 0 ? IdentityResult.Success : IdentityResult.Failed(PasswordErrors));

            public Task<IdentityResult> CreateAsync(MyHubUserDto user, string password)
            {
                CreateCalls.Add(user.UserEmail);
                if (CreateResult != null) return Task.FromResult(CreateResult);
                Seed(user.UserEmail, confirmed: false);
                return Task.FromResult(IdentityResult.Success);
            }

            public Task<MyHubUserDto?> FindByEmailAsync(string email)
                => Task.FromResult(_users.FirstOrDefault(u => string.Equals(u.UserEmail, email, StringComparison.OrdinalIgnoreCase)));

            public Task<MyHubUserDto?> FindByIdAsync(string id)
                => Task.FromResult(Guid.TryParse(id, out var g) ? _users.FirstOrDefault(u => u.Id == g) : null);

            public Task<IdentityResult> AddToRoleAsync(MyHubUserDto user, string role)
            {
                if (!_roles.TryGetValue(user.Id, out var list)) _roles[user.Id] = list = new List<string>();
                list.Add(role);
                return Task.FromResult(IdentityResult.Success);
            }

            public Task<string> GetUserIdAsync(MyHubUserDto user) => Task.FromResult(user.Id.ToString());
            public Task<string> GenerateEmailConfirmationTokenAsync(MyHubUserDto user) => Task.FromResult(TokenFor(user));
            public Task<bool> IsEmailConfirmedAsync(MyHubUserDto user) => Task.FromResult(user.IsActive);

            public Task<IdentityResult> ConfirmEmailAsync(MyHubUserDto user, string token)
            {
                if (token != TokenFor(user)) return Task.FromResult(IdentityResult.Failed(new IdentityErrorDescriber().InvalidToken()));
                user.IsActive = true;
                return Task.FromResult(IdentityResult.Success);
            }

            public Task<IList<string>> GetRolesAsync(MyHubUserDto user) => throw new NotImplementedException();
            public string? GetUserId(ClaimsPrincipal principal) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserAsync(ClaimsPrincipal principal) => throw new NotImplementedException();
            public Task<IdentityResult> SetUserNameAsync(MyHubUserDto user, string userName) => throw new NotImplementedException();
            public bool GetManagerSupportsUserEmail() => throw new NotImplementedException();
            public Task<string> GenerateChangeEmailTokenAsync(MyHubUserDto user, string newEmail) => throw new NotImplementedException();
            public Task<string?> GetEmailAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ChangeEmailAsync(MyHubUserDto user, string newEmail, string token) => throw new NotImplementedException();
            public Task<string> GeneratePasswordResetTokenAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<bool> HasPasswordAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ChangePasswordAsync(MyHubUserDto user, string currentPassword, string newPassword) => throw new NotImplementedException();
            public Task<bool> CheckPasswordAsync(MyHubUserDto user, string password) => throw new NotImplementedException();
            public Task<int> CountRecoveryCodesAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ResetAuthenticatorKeyAsync(MyHubUserDto user) => throw new NotImplementedException();
            public string GetAuthenticatorTokenProvider() => throw new NotImplementedException();
            public Task<string?> GetAuthenticatorKeyAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<bool> VerifyTwoFactorTokenAsync(MyHubUserDto user, string tokenProvider, string token) => throw new NotImplementedException();
            public Task<bool> GetTwoFactorEnabledAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IEnumerable<string>?> GenerateNewTwoFactorRecoveryCodesAsync(MyHubUserDto user, int number) => throw new NotImplementedException();
            public Task<IdentityResult> SetTwoFactorEnabledAsync(MyHubUserDto user, bool enabled) => throw new NotImplementedException();
            public Task<IdentityResult> DeleteAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> RemoveLoginAsync(MyHubUserDto user, string loginProvider, string providerKey) => throw new NotImplementedException();
            public Task<IList<UserLoginInfo>> GetLoginsAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<string?> GetPhoneNumberAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> SetPhoneNumberAsync(MyHubUserDto user, string phoneNumber) => throw new NotImplementedException();
            public Task<string> GetUserNameAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> AddLoginAsync(MyHubUserDto user, ExternalLoginInfo externalLoginInfo) => throw new NotImplementedException();
            public Task<IdentityResult> ResetPasswordAsync(MyHubUserDto user, string token, string newPassword) => throw new NotImplementedException();
            public string? GetUserName(ClaimsPrincipal claimsPrincipal) => throw new NotImplementedException();
            public Task<string> GetPasswordHashAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> RemoveFromRoleAsync(MyHubUserDto user, string roleName) => throw new NotImplementedException();
            public Task<Dictionary<string, string>> GetPersonalDataDictionaryToDownload(MyHubUserDto user) => throw new NotImplementedException();
        }
    }
}
