using System;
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
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Localization;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>Shared in-memory fakes and assertions for the handler-level tests of the <c>/account</c> controllers.</summary>
    internal static class AccountApiFakes
    {
        public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        /// <summary>A key limiter where every policy allows <paramref name="permitLimit"/> per window (100 by default).</summary>
        public static AccountKeyRateLimiter Limiter(string? policy = null, int permitLimit = 100)
        {
            var limits = new ConfigurationBuilder().AddInMemoryCollection(
                RateLimitingExtensions.Defaults.Keys.ToDictionary(
                    k => $"{RateLimitingExtensions.SectionName}:{k}:PermitLimit",
                    k => (string?)(k == policy ? permitLimit : 100).ToString()))
                .Build();
            return new AccountKeyRateLimiter(RateLimitingExtensions.ReadSettings(limits));
        }

        public static IConfiguration Config(string? websiteName = "MyHub", string? clientUrl = "https://example.test")
            => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebsiteName"] = websiteName,
                ["ClientUrl"] = clientUrl,
            }).Build();

        public static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        public static string Wire(IActionResult r) => JsonSerializer.Serialize(Assert.IsAssignableFrom<ObjectResult>(r).Value, WebJson);

        public static T AssertOk<T>(IActionResult result)
        {
            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);
            return Assert.IsType<T>(ok.Value);
        }

        public static ProblemDetails AssertProblem(IActionResult result, int status, string code)
        {
            var obj = Assert.IsAssignableFrom<ObjectResult>(result);
            Assert.Equal(status, obj.StatusCode);
            Assert.Contains(AccountProblems.ContentType, obj.ContentTypes);
            var problem = Assert.IsAssignableFrom<ProblemDetails>(obj.Value);
            Assert.Equal(code, problem.Extensions[AccountProblems.CodeKey]);
            return problem;
        }

        public static IDictionary<string, string[]> Errors(ProblemDetails p)
            => Assert.IsAssignableFrom<IDictionary<string, string[]>>(p.Extensions[AccountProblems.ErrorsKey]);

        /// <summary>The 429 of <c>AccountApiControllerBase.RateLimited</c>: a private result type, so only "not an ObjectResult / NoContent".</summary>
        public static void AssertRateLimited(IActionResult result)
        {
            Assert.IsNotAssignableFrom<ObjectResult>(result);
            Assert.IsNotType<NoContentResult>(result);
            Assert.EndsWith("RateLimitedResult", result.GetType().Name);
        }
    }

    /// <summary>Returns the key as the localized value, so tests can see which resource a mail used.</summary>
    internal sealed class KeyLocalizer<T> : IStringLocalizer<T>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
    }

    /// <summary>Runs every send immediately against a recorder, so tests see the mail synchronously.</summary>
    internal sealed class InlineAccountMail : IAccountEmailDispatcher
    {
        public sealed record Mail(string Purpose, string Kind, string To, string Subject, string Introduction, string? Link, string? Message);

        public List<Mail> Sent { get; } = new();

        public async Task DispatchAsync(string purpose, Func<IEmailService, Task<bool>> send)
        {
            var recorder = new Recorder();
            await send(recorder);
            Sent.AddRange(recorder.Sent.Select(s => s with { Purpose = purpose }));
        }

        private sealed class Recorder : IEmailService
        {
            public List<Mail> Sent { get; } = new();

            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
                => Add(new Mail("", "plain", recipientEmail, subject, introduction, null, message));

            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink)
                => Add(new Mail("", "activation", recipientEmail, subject, introduction, accountActivationLink, null));

            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink)
                => Add(new Mail("", "email-change", recipientEmail, subject, introduction, emailChangeLink, null));

            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink)
                => Add(new Mail("", "reset", recipientEmail, subject, introduction, resetPasswordLink, null));

            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
                => throw new NotImplementedException();

            private Task<bool> Add(Mail mail)
            {
                Sent.Add(mail);
                return Task.FromResult(true);
            }
        }
    }

    internal sealed class RecordingLogout : IAccountLogoutService
    {
        public int Calls { get; private set; }
        public HttpContext? LastContext { get; private set; }
        public List<string> Log { get; set; } = new();

        public Task LogoutAsync(HttpContext httpContext)
        {
            Calls++;
            LastContext = httpContext;
            Log.Add("logout");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// In-memory user store for the account controllers. Tokens: confirmation "confirm-{id}", change-email
    /// "change-{id}-{email}", password reset "reset-{id}".
    /// </summary>
    internal sealed class FakeAccountUsers : IMyHubUserManager
    {
        private readonly List<MyHubUserDto> _users = new();

        public IReadOnlyList<MyHubUserDto> All => _users;
        public Dictionary<Guid, Dictionary<string, string>> PersonalData { get; } = new();

        public MyHubUserDto Seed(string email, bool confirmed = true)
        {
            var user = new MyHubUserDto(Guid.NewGuid(), email, string.Empty, confirmed, string.Empty, DateTime.MinValue, DateTime.MinValue, null);
            _users.Add(user);
            return user;
        }

        public void Remove(MyHubUserDto user) => _users.Remove(user);

        public Task<MyHubUserDto?> FindByEmailAsync(string email)
            => Task.FromResult(_users.FirstOrDefault(u => string.Equals(u.UserEmail, email, StringComparison.OrdinalIgnoreCase)));

        public Task<MyHubUserDto?> FindByIdAsync(string id)
            => Task.FromResult(Guid.TryParse(id, out var g) ? _users.FirstOrDefault(u => u.Id == g) : null);

        public Task<string?> GetEmailAsync(MyHubUserDto user) => Task.FromResult<string?>(user.UserEmail);
        public Task<string> GetUserIdAsync(MyHubUserDto user) => Task.FromResult(user.Id.ToString());
        public Task<bool> IsEmailConfirmedAsync(MyHubUserDto user) => Task.FromResult(user.IsActive);
        public Task<string> GenerateEmailConfirmationTokenAsync(MyHubUserDto user) => Task.FromResult("confirm-" + user.Id);
        public Task<string> GenerateChangeEmailTokenAsync(MyHubUserDto user, string newEmail) => Task.FromResult($"change-{user.Id}-{newEmail}");
        public Task<string> GeneratePasswordResetTokenAsync(MyHubUserDto user) => Task.FromResult("reset-" + user.Id);

        public Task<Dictionary<string, string>> GetPersonalDataDictionaryToDownload(MyHubUserDto user)
            => Task.FromResult(PersonalData.TryGetValue(user.Id, out var d) ? d : new Dictionary<string, string> { ["Email"] = user.UserEmail });

        public Task<IdentityResult> ValidatePasswordAsync(string email, string password) => throw new NotImplementedException();
        public Task<IdentityResult> CreateAsync(MyHubUserDto user, string password) => throw new NotImplementedException();
        public Task<IdentityResult> AddToRoleAsync(MyHubUserDto user, string role) => throw new NotImplementedException();
        public Task<IdentityResult> ConfirmEmailAsync(MyHubUserDto user, string token) => throw new NotImplementedException();
        public Task<IList<string>> GetRolesAsync(MyHubUserDto user) => throw new NotImplementedException();
        public string? GetUserId(ClaimsPrincipal principal) => throw new NotImplementedException();
        public Task<MyHubUserDto> GetUserAsync(ClaimsPrincipal principal) => throw new NotImplementedException();
        public Task<IdentityResult> SetUserNameAsync(MyHubUserDto user, string userName) => throw new NotImplementedException();
        public bool GetManagerSupportsUserEmail() => throw new NotImplementedException();
        public Task<IdentityResult> ChangeEmailAsync(MyHubUserDto user, string newEmail, string token) => throw new NotImplementedException();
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
    }
}
