using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;
using Microsoft.Net.Http.Headers;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-239 (RR-API-17, design razor-removal §2.2 "Account management"): the Identity <c>Account/Manage/*</c> Razor
    /// pages as JSON — profile, password, email change, authenticator 2FA, personal data download and account delete.
    /// <list type="bullet">
    /// <item>Auth: the Identity application cookie (<see cref="RequireAccountSessionAttribute"/>); anonymous → 401
    /// ProblemDetails, never a redirect. Only <c>POST /account/confirm-email-change</c> (the emailed link) is anonymous.</item>
    /// <item>Step-up: change-email, 2FA disable / reset / recovery codes, personal data and delete need
    /// <c>currentPassword</c> (change-password has it by nature). A wrong one → 400 <c>incorrect_password</c> and counts
    /// toward lockout (incl. the admin alert, A3); a locked-out account is refused even with the right one.</item>
    /// <item>Rate limit: every password- or code-checking endpoint takes a permit from the per-user
    /// <see cref="RateLimitingExtensions.AccountManage"/> bucket BEFORE checking anything (429 <c>rate_limited</c>).</item>
    /// <item>Recovery codes appear in exactly one response and are never retrievable later; the whole <c>/account</c>
    /// group answers <c>Cache-Control: no-store</c>.</item>
    /// </list>
    /// Address stays on <c>GET/PUT /Address</c>. External logins are not ported (none configured). Route-group rules
    /// (flag, CSRF, JSON-only, no-store, ProblemDetails) come from <see cref="AccountApiControllerBase"/>.
    /// </summary>
    [Route("account")]
    [RequireAccountSession]
    public sealed class AccountManageController : AccountApiControllerBase
    {
        public const string CheckEmail = "check_email";
        public const string Confirmed = "confirmed";
        public const string PersonalDataFileName = "PersonalData.json";
        private const string DefaultIssuer = "MyHub";

        public sealed record ProfileResponse(string Email, bool EmailConfirmed, string? PhoneNumber, bool HasPassword, bool TwoFactorEnabled);
        public sealed record UpdateProfileRequest([Phone] string? PhoneNumber);
        public sealed record ChangePasswordRequest([Required] string? CurrentPassword, [Required] string? NewPassword);
        public sealed record ChangeEmailRequest([Required, EmailAddress] string? NewEmail, [Required] string? CurrentPassword);
        public sealed record ConfirmEmailChangeRequest([Required] string? UserId, [Required, EmailAddress] string? Email, [Required] string? Code);
        public sealed record CurrentPasswordRequest([Required] string? CurrentPassword);
        public sealed record VerifyAuthenticatorRequest([Required] string? Code);

        public sealed record StatusResponse(string Status);
        public sealed record TwoFactorResponse(bool Enabled, int RecoveryCodesLeft, bool BrowserRemembered);
        public sealed record AuthenticatorResponse(string SharedKey, string AuthenticatorUri);
        public sealed record RecoveryCodesResponse(IReadOnlyList<string>? RecoveryCodes);

        // One instance for every 202 of change-email, so the "link sent" and "address taken" branches cannot drift apart.
        private static readonly StatusResponse CheckEmailResponse = new(CheckEmail);

        private readonly IAccountManageService _manage;
        private readonly IMyHubUserManager _users;
        private readonly IAccountDeletionService _deletion;
        private readonly IAccountLogoutService _logout;
        private readonly IAccountLinkBuilder _links;
        private readonly IAccountEmailDispatcher _mail;
        private readonly AccountKeyRateLimiter _keyLimiter;
        private readonly IStringLocalizer<AccountManageController> _localizer;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AccountManageController> _logger;

        public AccountManageController(
            IAccountManageService manage,
            IMyHubUserManager users,
            IAccountDeletionService deletion,
            IAccountLogoutService logout,
            IAccountLinkBuilder links,
            IAccountEmailDispatcher mail,
            AccountKeyRateLimiter keyLimiter,
            IStringLocalizer<AccountManageController> localizer,
            IConfiguration configuration,
            ILogger<AccountManageController> logger)
        {
            _manage = manage;
            _users = users;
            _deletion = deletion;
            _logout = logout;
            _links = links;
            _mail = mail;
            _keyLimiter = keyLimiter;
            _localizer = localizer;
            _configuration = configuration;
            _logger = logger;
        }

        // ------------------------------------------------------------------ profile

        /// <summary>GET /account/manage/profile → 200 <c>{email, emailConfirmed, phoneNumber, hasPassword, twoFactorEnabled}</c>.</summary>
        [HttpGet("manage/profile")]
        public async Task<IActionResult> GetProfile()
        {
            var profile = await _manage.GetProfileAsync(UserId);
            if (profile == null) return Unauthenticated();
            return Ok(new ProfileResponse(profile.Email, profile.EmailConfirmed, profile.PhoneNumber, profile.HasPassword, profile.TwoFactorEnabled));
        }

        /// <summary>PUT /account/manage/profile <c>{phoneNumber}</c> → 204 | 400 <c>validation_failed</c>. Null/blank clears it.</summary>
        [HttpPut("manage/profile")]
        public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequest request)
        {
            var result = await _manage.SetPhoneNumberAsync(UserId, request.PhoneNumber);
            if (result.Succeeded) return NoContent();
            return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed,
                "One or more validation errors occurred.", IdentityErrors("phoneNumber", result.Errors));
        }

        // ------------------------------------------------------------------ password

        /// <summary>
        /// POST /account/manage/change-password <c>{currentPassword, newPassword}</c> → 204 (sign-in cookie refreshed,
        /// every OTHER refresh-token family revoked) | 400 <c>incorrect_password</c> | 400 <c>validation_failed</c>
        /// (Identity policy codes in <c>errors.password</c>) | 429.
        /// </summary>
        [HttpPost("manage/change-password")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            var currentRefreshToken = Request.Cookies[AccountLogoutService.RefreshTokenCookie];
            var result = await _manage.ChangePasswordAsync(UserId, request.CurrentPassword!, request.NewPassword!, currentRefreshToken);
            if (result.Succeeded)
            {
                _logger.LogInformation("User {UserId} changed their password; their other refresh-token families were revoked.", UserId);
                return NoContent();
            }
            if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch))) return IncorrectPassword();
            return AccountProblems.PasswordPolicyFailed(HttpContext, result.Errors);
        }

        // ------------------------------------------------------------------ email

        /// <summary>
        /// POST /account/manage/change-email <c>{newEmail, currentPassword}</c> → 202 <c>{status:"check_email"}</c> ALWAYS
        /// for a new address: a free address gets the confirmation link, an address that already has an account gets an
        /// "account exists" notice instead (nothing changes; the caller cannot tell which) | 400 <c>email_unchanged</c> |
        /// 400 <c>incorrect_password</c> | 400 <c>validation_failed</c> | 429.
        /// </summary>
        [HttpPost("manage/change-email")]
        public async Task<IActionResult> ChangeEmail([FromBody] ChangeEmailRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            var user = await _users.FindByIdAsync(UserId);
            if (user == null) return Unauthenticated();

            var newEmail = request.NewEmail!.Trim();
            var currentEmail = await _users.GetEmailAsync(user);
            if (string.Equals(newEmail, currentEmail, StringComparison.OrdinalIgnoreCase))
                return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.EmailUnchanged, "The new email is the same as the current one.");

            var websiteName = WebsiteName();
            if (await _users.FindByEmailAsync(newEmail) != null)
            {
                var login = _links.Login();
                await _mail.DispatchAsync("email-change-address-taken", email => email.SendEmailAsync(
                    newEmail,
                    $"Email change attempt at {websiteName}",
                    "Someone tried to move an account to your email address",
                    $"Someone asked to change the email address of an account at {websiteName} to this address. " +
                    "This address already belongs to an account, so nothing was changed. " +
                    $"To sign in to your account, go to {login}. If this was not you, you can ignore this email.",
                    websiteName));
            }
            else
            {
                var code = await _users.GenerateChangeEmailTokenAsync(user, newEmail);
                var link = _links.ConfirmEmailChange(user.Id.ToString(), newEmail, WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code)));
                // Localized on the request thread (request culture), sent off it. Same arguments as Manage/Email.cshtml.cs.
                var subject = _localizer["ConfirmEmail"].Value;
                var introduction = _localizer["ConfirmEmailSubject"].Value;
                await _mail.DispatchAsync("email-change", email =>
                    email.SendEmailChangeLinkAsync(newEmail, subject, introduction, websiteName, link));
            }
            return StatusCode(StatusCodes.Status202Accepted, CheckEmailResponse);
        }

        /// <summary>
        /// POST /account/confirm-email-change <c>{userId, email, code}</c> (anonymous: the emailed link) → 200
        /// <c>{status:"confirmed"}</c> | 400 <c>invalid_or_expired_link</c> (unknown user, malformed / wrong / reused /
        /// expired code, address taken meanwhile) | 429. Email and user name both change; the sign-in cookie is refreshed
        /// only for a browser already signed in as that user.
        /// </summary>
        [AllowAnonymous]
        [HttpPost("confirm-email-change")]
        [EnableRateLimiting(RateLimitingExtensions.AccountConfirm)]
        public async Task<IActionResult> ConfirmEmailChange([FromBody] ConfirmEmailChangeRequest request)
        {
            string token;
            try
            {
                token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(request.Code!.Trim()));
            }
            catch (FormatException)
            {
                return InvalidOrExpiredLink();
            }

            var result = await _manage.ConfirmEmailChangeAsync(request.UserId!.Trim(), request.Email!.Trim(), token);
            if (!result.Succeeded) return InvalidOrExpiredLink();
            _logger.LogInformation("User {UserId} confirmed an email change.", request.UserId);
            return Ok(new StatusResponse(Confirmed));
        }

        /// <summary>
        /// POST /account/manage/send-verification-email <c>{}</c> → 202 <c>{status:"check_email"}</c>. Sends a new
        /// activation link to the current address only while it is unconfirmed.
        /// </summary>
        [HttpPost("manage/send-verification-email")]
        [EnableRateLimiting(RateLimitingExtensions.AccountEmail)]
        public async Task<IActionResult> SendVerificationEmail()
        {
            var user = await _users.FindByIdAsync(UserId);
            if (user == null) return Unauthenticated();

            if (!await _users.IsEmailConfirmedAsync(user))
            {
                var code = await _users.GenerateEmailConfirmationTokenAsync(user);
                var link = _links.ConfirmEmail(user.Id.ToString(), WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code)));
                var websiteName = WebsiteName();
                var websiteUrl = _configuration.GetValue<string>("ClientUrl") ?? string.Empty;
                var subject = $"{_localizer["ConfirmYourAccountAt"].Value} {websiteName}";
                var introduction = $"{_localizer["RegisterMailSubject"].Value} {websiteName}: {websiteUrl}";
                var recipient = user.UserEmail;
                await _mail.DispatchAsync("account-activation", email =>
                    email.SendAccountActivationEmailAsync(recipient, subject, introduction, websiteUrl, websiteName, link));
            }
            return StatusCode(StatusCodes.Status202Accepted, CheckEmailResponse);
        }

        // ------------------------------------------------------------------ 2FA

        /// <summary>GET /account/manage/2fa → 200 <c>{enabled, recoveryCodesLeft, browserRemembered}</c>.</summary>
        [HttpGet("manage/2fa")]
        public async Task<IActionResult> GetTwoFactor()
        {
            var info = await _manage.GetTwoFactorAsync(UserId);
            return Ok(new TwoFactorResponse(info.Enabled, info.RecoveryCodesLeft, info.BrowserRemembered));
        }

        /// <summary>
        /// POST /account/manage/2fa/authenticator <c>{}</c> → 200 <c>{sharedKey, authenticatorUri}</c>. Creates a key
        /// only when the user has none; never resets an existing one (use <c>2fa/authenticator/reset</c> for that).
        /// </summary>
        [HttpPost("manage/2fa/authenticator")]
        public async Task<IActionResult> Authenticator()
        {
            var setup = await _manage.GetOrCreateAuthenticatorAsync(UserId, WebsiteName());
            return Ok(new AuthenticatorResponse(setup.SharedKey, setup.AuthenticatorUri));
        }

        /// <summary>
        /// POST /account/manage/2fa/authenticator/verify <c>{code}</c> → 200 <c>{recoveryCodes: string[] | null}</c>
        /// (2FA enabled; codes only when the user had none, returned this once) | 400 <c>invalid_two_factor_code</c> | 429.
        /// </summary>
        [HttpPost("manage/2fa/authenticator/verify")]
        public async Task<IActionResult> VerifyAuthenticator([FromBody] VerifyAuthenticatorRequest request)
        {
            var limited = AcquireManagePermit();
            if (limited != null) return limited;

            var verification = await _manage.VerifyAuthenticatorAsync(UserId, request.Code!);
            if (!verification.Valid)
                return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidTwoFactorCode, "The authenticator code is invalid.");
            _logger.LogInformation("User {UserId} enabled 2FA with an authenticator app.", UserId);
            return Ok(new RecoveryCodesResponse(verification.RecoveryCodes));
        }

        /// <summary>POST /account/manage/2fa/disable <c>{currentPassword}</c> → 204 | 400 <c>incorrect_password</c> | 429.</summary>
        [HttpPost("manage/2fa/disable")]
        public async Task<IActionResult> DisableTwoFactor([FromBody] CurrentPasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            await _manage.DisableTwoFactorAsync(UserId);
            _logger.LogInformation("User {UserId} disabled 2FA.", UserId);
            return NoContent();
        }

        /// <summary>
        /// POST /account/manage/2fa/authenticator/reset <c>{currentPassword}</c> → 204 (2FA disabled, new key) | 400
        /// <c>incorrect_password</c> | 429.
        /// </summary>
        [HttpPost("manage/2fa/authenticator/reset")]
        public async Task<IActionResult> ResetAuthenticator([FromBody] CurrentPasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            await _manage.ResetAuthenticatorAsync(UserId);
            _logger.LogInformation("User {UserId} reset their authenticator app key.", UserId);
            return NoContent();
        }

        /// <summary>
        /// POST /account/manage/2fa/recovery-codes <c>{currentPassword}</c> → 200 <c>{recoveryCodes}</c> (a new set, the
        /// old one stops working; returned this once) | 400 <c>two_factor_not_enabled</c> | 400 <c>incorrect_password</c> | 429.
        /// </summary>
        [HttpPost("manage/2fa/recovery-codes")]
        public async Task<IActionResult> RegenerateRecoveryCodes([FromBody] CurrentPasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            var codes = await _manage.RegenerateRecoveryCodesAsync(UserId);
            if (codes == null)
                return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.TwoFactorNotEnabled,
                    "Two-factor authentication is not enabled.");
            _logger.LogInformation("User {UserId} generated new 2FA recovery codes.", UserId);
            return Ok(new RecoveryCodesResponse(codes));
        }

        /// <summary>POST /account/manage/2fa/forget-browser <c>{}</c> → 204 (the remember-this-browser cookie is deleted).</summary>
        [HttpPost("manage/2fa/forget-browser")]
        public async Task<IActionResult> ForgetBrowser()
        {
            await _manage.ForgetBrowserAsync();
            return NoContent();
        }

        // ------------------------------------------------------------------ personal data

        /// <summary>
        /// POST /account/manage/personal-data <c>{currentPassword}</c> → 200 <c>application/json</c>,
        /// <c>Content-Disposition: attachment; filename=PersonalData.json</c> | 400 <c>incorrect_password</c> | 429.
        /// </summary>
        [HttpPost("manage/personal-data")]
        public async Task<IActionResult> DownloadPersonalData([FromBody] CurrentPasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            var user = await _users.FindByIdAsync(UserId);
            if (user == null) return Unauthenticated();

            _logger.LogInformation("User with ID '{UserId}' asked for their personal data.", UserId);
            var personalData = await _users.GetPersonalDataDictionaryToDownload(user);
            Response.Headers[HeaderNames.ContentDisposition] = $"attachment; filename={PersonalDataFileName}";
            return new FileContentResult(JsonSerializer.SerializeToUtf8Bytes(personalData), "application/json");
        }

        /// <summary>
        /// POST /account/manage/delete <c>{currentPassword}</c> → 204 and every session cookie cleared | 400
        /// <c>incorrect_password</c> | 429. Runs the Stripe / Hangfire / refund cleanup
        /// (<see cref="IAccountDeletionService"/>).
        /// </summary>
        [HttpPost("manage/delete")]
        public async Task<IActionResult> Delete([FromBody] CurrentPasswordRequest request)
        {
            var refused = await StepUpAsync(request.CurrentPassword);
            if (refused != null) return refused;

            var user = await _users.FindByIdAsync(UserId);
            if (user == null) return Unauthenticated();

            await _deletion.DeleteAsync(user);
            // Identity cookies signed out, stac/ltrt deleted (the refresh tokens are already gone).
            await _logout.LogoutAsync(HttpContext);
            return NoContent();
        }

        // ------------------------------------------------------------------ helpers

        private string UserId => (string)HttpContext.Items[RequireAccountSessionAttribute.UserIdItemKey]!;

        /// <summary>
        /// The per-user <see cref="RateLimitingExtensions.AccountManage"/> permit, then the step-up password check. Null
        /// when the request may proceed, else the 429 / 400 <c>incorrect_password</c> answer.
        /// </summary>
        private async Task<IActionResult?> StepUpAsync(string? currentPassword)
        {
            var limited = AcquireManagePermit();
            if (limited != null) return limited;

            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();
            if (await _manage.VerifyCurrentPasswordAsync(UserId, currentPassword ?? string.Empty, clientIp)) return null;

            _logger.LogInformation("Step-up password check failed for user {UserId}.", UserId);
            return IncorrectPassword();
        }

        private IActionResult? AcquireManagePermit()
            => _keyLimiter.TryAcquireForUser(RateLimitingExtensions.AccountManage, UserId, out var retryAfter)
                ? null
                : RateLimited(retryAfter);

        private IActionResult IncorrectPassword() => AccountProblem(StatusCodes.Status400BadRequest,
            AccountErrorCodes.IncorrectPassword, "The current password is incorrect.");

        private IActionResult InvalidOrExpiredLink() => AccountProblem(StatusCodes.Status400BadRequest,
            AccountErrorCodes.InvalidOrExpiredLink, "This email change link is invalid or has expired.");

        // The user vanished between the session filter and here (deleted concurrently): same answer as anonymous.
        private IActionResult Unauthenticated() => AccountProblem(StatusCodes.Status401Unauthorized,
            AccountErrorCodes.Unauthorized, "Sign in to manage your account.");

        private string WebsiteName()
        {
            var name = _configuration.GetValue<string>("WebsiteName");
            return string.IsNullOrWhiteSpace(name) ? DefaultIssuer : name;
        }

        private static IDictionary<string, string[]> IdentityErrors(string field, IEnumerable<IdentityError> errors)
            => new Dictionary<string, string[]>
            {
                [field] = errors.Select(e => e.Code).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToArray()
            };
    }
}
