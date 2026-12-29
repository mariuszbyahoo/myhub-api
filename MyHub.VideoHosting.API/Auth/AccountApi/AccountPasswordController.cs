using System.ComponentModel.DataAnnotations;
using System.Text;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-237 (RR-API-16, design razor-removal §2.2 "Password reset"): forgot-password and reset-password as JSON,
    /// replacing the <c>ForgotPassword</c> and <c>ResetPassword</c> Razor pages.
    /// <para>
    /// No user enumeration: <c>forgot-password</c> answers a byte-identical 202 whether the email is unknown,
    /// unconfirmed or a confirmed account, and the mail goes out off the request path
    /// (<see cref="IAccountEmailDispatcher"/>) so SMTP latency does not tell them apart either. <c>reset-password</c>
    /// answers an unknown email exactly like a wrong code (400 <c>invalid_or_expired_link</c>); the password policy is
    /// only reported once the code has been verified, so it cannot be used to probe accounts.
    /// </para>
    /// On a successful reset every refresh-token family of the user is revoked and any lockout is cleared
    /// (<see cref="IAccountPasswordResetService"/>). Route-group rules (flag, CSRF, JSON-only, no-store, ProblemDetails)
    /// come from <see cref="AccountApiControllerBase"/>.
    /// </summary>
    [Route("account")]
    public sealed class AccountPasswordController : AccountApiControllerBase
    {
        public const string CheckEmail = "check_email";

        public sealed record ForgotPasswordRequest([Required, EmailAddress] string? Email);
        public sealed record ResetPasswordRequest([Required, EmailAddress] string? Email, [Required] string? Code, [Required] string? Password);

        public sealed record StatusResponse(string Status);

        // One instance for every 202, so the "sent" and "not sent" branches cannot drift apart by accident.
        private static readonly StatusResponse CheckEmailResponse = new(CheckEmail);

        private readonly IMyHubUserManager _users;
        private readonly IAccountPasswordResetService _reset;
        private readonly IAccountLinkBuilder _links;
        private readonly IAccountEmailDispatcher _mail;
        private readonly AccountKeyRateLimiter _keyLimiter;
        private readonly IStringLocalizer<AccountPasswordController> _localizer;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AccountPasswordController> _logger;

        public AccountPasswordController(
            IMyHubUserManager users,
            IAccountPasswordResetService reset,
            IAccountLinkBuilder links,
            IAccountEmailDispatcher mail,
            AccountKeyRateLimiter keyLimiter,
            IStringLocalizer<AccountPasswordController> localizer,
            IConfiguration configuration,
            ILogger<AccountPasswordController> logger)
        {
            _users = users;
            _reset = reset;
            _links = links;
            _mail = mail;
            _keyLimiter = keyLimiter;
            _localizer = localizer;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// POST /account/forgot-password <c>{email}</c> → 202 <c>{status:"check_email"}</c> always | 400
        /// <c>validation_failed</c> (missing/malformed email) | 429. A reset link (an SPA route, via
        /// <see cref="IAccountLinkBuilder.ResetPassword"/>) is mailed only to an existing, CONFIRMED account.
        /// </summary>
        [HttpPost("forgot-password")]
        [EnableRateLimiting(RateLimitingExtensions.AccountEmail)]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request)
        {
            if (!_keyLimiter.TryAcquireForEmail(RateLimitingExtensions.AccountEmailPerEmail, request.Email, out var retryAfter))
                return RateLimited(retryAfter);

            var user = await _users.FindByEmailAsync(request.Email!.Trim());
            if (user != null && await _users.IsEmailConfirmedAsync(user))
            {
                var code = await _users.GeneratePasswordResetTokenAsync(user);
                var link = _links.ResetPassword(WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code)));
                // Localized on the request thread (request culture), sent off it.
                var subject = _localizer["ForgotPasswordEmailSubject"].Value;
                var introduction = _localizer["ForgotPasswordEmailTxt"].Value;
                var websiteName = _configuration.GetValue<string>("WebsiteName") ?? string.Empty;
                var recipient = user.UserEmail;

                await _mail.DispatchAsync("password-reset", email =>
                    email.SendResetPasswordLinkAsync(recipient, subject, introduction, websiteName, link));
            }
            return StatusCode(StatusCodes.Status202Accepted, CheckEmailResponse);
        }

        /// <summary>
        /// POST /account/reset-password <c>{email, code, password}</c> → 204 | 400 <c>invalid_or_expired_link</c>
        /// (unknown email, malformed, wrong, reused or expired code) | 400 <c>validation_failed</c> (missing/malformed
        /// fields; Identity password-policy codes in <c>errors.password</c>, reported only for a valid code) | 429.
        /// <c>code</c> is the base64url value from the emailed link.
        /// </summary>
        [HttpPost("reset-password")]
        [EnableRateLimiting(RateLimitingExtensions.AccountReset)]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request)
        {
            var user = await _users.FindByEmailAsync(request.Email!.Trim());
            if (user == null) return InvalidOrExpiredLink();

            string token;
            try
            {
                token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(request.Code!.Trim()));
            }
            catch (FormatException)
            {
                return InvalidOrExpiredLink();
            }

            var result = await _reset.ResetPasswordAsync(user.Id, token, request.Password!);
            if (result.Succeeded)
            {
                _logger.LogInformation("User {UserId} reset their password; all refresh-token families revoked.", user.Id);
                return NoContent();
            }

            if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken)))
                return InvalidOrExpiredLink();

            return AccountProblems.PasswordPolicyFailed(HttpContext, result.Errors);
        }

        private IActionResult InvalidOrExpiredLink() => AccountProblem(StatusCodes.Status400BadRequest,
            AccountErrorCodes.InvalidOrExpiredLink, "This password reset link is invalid or has expired.");
    }
}
