using System.ComponentModel.DataAnnotations;
using System.Text;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-236 (RR-API-15, design razor-removal §2.2 "Registration and email confirmation", §1.5 F4/F8): register,
    /// confirm-email and resend-confirmation as JSON, replacing <c>Register</c>, <c>ConfirmEmail</c> and
    /// <c>ResendEmailConfirmation</c> Razor pages.
    /// <para>
    /// No user enumeration (F4): <c>register</c> and <c>resend-confirmation</c> answer a byte-identical 202 whether or
    /// not the email belongs to an account. What differs is only what lands in that mailbox, which only its owner
    /// can read. The 400s depend on the submitted input alone (password policy, a disposable DOMAIN), never on whether
    /// the account exists. Mails go out off the request path (<see cref="IAccountEmailDispatcher"/>), so their cost is
    /// not visible in the response time either, and a send failure is still a 202 (logged; F8: the account stays, a
    /// resend exists).
    /// </para>
    /// Route-group rules (flag, CSRF, JSON-only, no-store, ProblemDetails) come from <see cref="AccountApiControllerBase"/>.
    /// </summary>
    [Route("account")]
    public sealed class AccountRegistrationController : AccountApiControllerBase
    {
        public const string CheckEmail = "check_email";
        public const string Confirmed = "confirmed";
        public const string EmailField = "email";

        public sealed record RegisterRequest([Required, EmailAddress] string? Email, [Required] string? Password, string? LoginChallenge);
        public sealed record ConfirmEmailRequest([Required] string? UserId, [Required] string? Code);
        public sealed record ResendConfirmationRequest([Required, EmailAddress] string? Email);

        public sealed record StatusResponse(string Status);

        // One instance for every 202, so "existing" and "new" cannot drift apart by accident.
        private static readonly StatusResponse CheckEmailResponse = new(CheckEmail);

        // Equalises the response time of the "already registered" branch with the "create" branch, which hashes the
        // password inside CreateAsync. Same algorithm and default iteration count as Identity's hasher.
        private static readonly PasswordHasher<object> TimingHasher = new();
        private static readonly object TimingUser = new();

        private readonly IMyHubUserManager _users;
        private readonly IAccountLinkBuilder _links;
        private readonly IAccountEmailDispatcher _mail;
        private readonly DisposableEmailDomainBlocklist _disposableDomains;
        private readonly IStripeCustomerService _stripeCustomers;
        private readonly AccountKeyRateLimiter _keyLimiter;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AccountRegistrationController> _logger;

        public AccountRegistrationController(
            IMyHubUserManager users,
            IAccountLinkBuilder links,
            IAccountEmailDispatcher mail,
            DisposableEmailDomainBlocklist disposableDomains,
            IStripeCustomerService stripeCustomers,
            AccountKeyRateLimiter keyLimiter,
            IConfiguration configuration,
            ILogger<AccountRegistrationController> logger)
        {
            _users = users;
            _links = links;
            _mail = mail;
            _disposableDomains = disposableDomains;
            _stripeCustomers = stripeCustomers;
            _keyLimiter = keyLimiter;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// POST /account/register <c>{email, password, loginChallenge?}</c> → 202 <c>{status:"check_email"}</c> for every
        /// valid request, INCLUDING an email that already has an account (then nothing is created and the owner gets an
        /// "already registered" notice) | 400 <c>disposable_email</c> (KAN-90, domain only) | 400 <c>validation_failed</c>
        /// (missing/malformed fields; Identity password-policy codes in <c>errors.password</c>) | 429.
        /// <c>loginChallenge</c> is accepted and not yet acted on (RR-API-14).
        /// </summary>
        [HttpPost("register")]
        [EnableRateLimiting(RateLimitingExtensions.AccountRegister)]
        public async Task<IActionResult> Register([FromBody] RegisterRequest request)
        {
            if (!_keyLimiter.TryAcquireForEmail(RateLimitingExtensions.AccountRegisterPerEmail, request.Email, out var retryAfter))
                return RateLimited(retryAfter);

            var email = request.Email!.Trim();
            var password = request.Password!;

            // KAN-90: checked before anything is looked up or created. Depends on the domain only, so it reveals nothing
            // about existing accounts. Log the domain, never the address.
            if (_disposableDomains.IsDisposable(email))
            {
                _logger.LogInformation("Registration refused ({Code}): disposable email domain {Domain}",
                    DisposableEmailDomainBlocklist.RejectionCode, DisposableEmailDomainBlocklist.DomainOf(email));
                return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.DisposableEmail,
                    DisposableEmailDomainBlocklist.RejectionMessage,
                    new Dictionary<string, string[]> { [EmailField] = new[] { AccountErrorCodes.DisposableEmail } });
            }

            // Password policy for EVERY request, before the existence check: a weak password is a 400 for a taken and a
            // free email alike (CreateAsync alone would only report it for a free one).
            var policy = await _users.ValidatePasswordAsync(email, password);
            if (!policy.Succeeded)
                return AccountProblems.PasswordPolicyFailed(HttpContext, policy.Errors);

            var existing = await _users.FindByEmailAsync(email);
            if (existing != null)
            {
                TimingHasher.HashPassword(TimingUser, password);
                await NotifyAlreadyRegisteredAsync(existing.UserEmail);
                return CheckEmailAccepted();
            }

            var created = await _users.CreateAsync(
                new MyHubUserDto(Guid.Empty, email, string.Empty, false, string.Empty, DateTime.MinValue, DateTime.MinValue, null),
                password);
            if (!created.Succeeded)
            {
                // A concurrent registration of the same address won the race: it is an existing account now, and its
                // owner already gets an activation mail from the winning request. Same 202, nothing else to do.
                if (created.Errors.All(IsDuplicateError))
                {
                    _logger.LogInformation("Registration lost a race against a concurrent registration of the same email.");
                    return CheckEmailAccepted();
                }
                // Identity's user validator (e.g. characters UserName does not allow). Depends on the input only.
                return AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed,
                    "One or more validation errors occurred.",
                    new Dictionary<string, string[]> { [EmailField] = created.Errors.Select(e => e.Code).Distinct().ToArray() });
            }

            var user = await _users.FindByEmailAsync(email);
            if (user == null)
            {
                _logger.LogError("Registration created an account but it could not be read back; no activation email sent.");
                return CheckEmailAccepted();
            }

            var role = await _users.AddToRoleAsync(user, RoleNames.NonSubscriber);
            if (role.Succeeded)
                _logger.LogInformation("User {UserId} created a new account with password.", user.Id);
            else
                _logger.LogError("User {UserId} was created but could not be added to role {Role}.", user.Id, RoleNames.NonSubscriber);

            // F8: the account stays even if the mail fails; the owner can use resend-confirmation.
            await SendActivationEmailAsync(user,
                "Account confirmation {0}",
                "You received this email because you requested to register an account at {0}: {1}");
            return CheckEmailAccepted();
        }

        /// <summary>
        /// POST /account/confirm-email <c>{userId, code}</c> → 200 <c>{status:"confirmed"}</c> (idempotent: a valid code
        /// for an already confirmed account is 200 again) | 400 <c>invalid_or_expired_link</c> (unknown user, malformed,
        /// wrong or expired code) | 429. On the FIRST confirmation a Stripe customer is created, best effort: a failure
        /// is logged and never turns the confirmation into an error.
        /// </summary>
        [HttpPost("confirm-email")]
        [EnableRateLimiting(RateLimitingExtensions.AccountConfirm)]
        public async Task<IActionResult> ConfirmEmail([FromBody] ConfirmEmailRequest request)
        {
            var user = await _users.FindByIdAsync(request.UserId!.Trim());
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

            var wasConfirmed = await _users.IsEmailConfirmedAsync(user);
            var result = await _users.ConfirmEmailAsync(user, token);
            if (!result.Succeeded) return InvalidOrExpiredLink();

            // Only on the unconfirmed -> confirmed transition: CreateStripeCustomer is not idempotent (every call creates
            // another Stripe customer), and a repeated click on the link must not create duplicates.
            if (!wasConfirmed) CreateStripeCustomerBestEffort(user);

            return Ok(new StatusResponse(Confirmed));
        }

        /// <summary>
        /// POST /account/resend-confirmation <c>{email}</c> → 202 <c>{status:"check_email"}</c> always (unknown,
        /// confirmed or unconfirmed account alike) | 400 <c>validation_failed</c> (missing/malformed email) | 429.
        /// A mail is sent only when the account exists AND is not confirmed yet (F4).
        /// </summary>
        [HttpPost("resend-confirmation")]
        [EnableRateLimiting(RateLimitingExtensions.AccountEmail)]
        public async Task<IActionResult> ResendConfirmation([FromBody] ResendConfirmationRequest request)
        {
            if (!_keyLimiter.TryAcquireForEmail(RateLimitingExtensions.AccountEmailPerEmail, request.Email, out var retryAfter))
                return RateLimited(retryAfter);

            var user = await _users.FindByEmailAsync(request.Email!.Trim());
            if (user != null && !await _users.IsEmailConfirmedAsync(user))
            {
                await SendActivationEmailAsync(user,
                    "Confirm your account at {0}",
                    "You received this email because you registered a new account at {0}: {1}");
            }
            return CheckEmailAccepted();
        }

        private IActionResult CheckEmailAccepted() => StatusCode(StatusCodes.Status202Accepted, CheckEmailResponse);

        private IActionResult InvalidOrExpiredLink() => AccountProblem(StatusCodes.Status400BadRequest,
            AccountErrorCodes.InvalidOrExpiredLink, "This confirmation link is invalid or has expired.");

        private static bool IsDuplicateError(IdentityError error)
            => error.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName);

        private async Task SendActivationEmailAsync(MyHubUserDto user, string subjectFormat, string introductionFormat)
        {
            var userId = await _users.GetUserIdAsync(user);
            var code = await _users.GenerateEmailConfirmationTokenAsync(user);
            code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code));
            // RR-API-20: the SPA confirm-email route; no returnUrl (design §2.8).
            var link = _links.ConfirmEmail(userId, code);
            var (websiteName, websiteUrl) = Website();
            var recipient = user.UserEmail;

            await _mail.DispatchAsync("account-activation", email => email.SendAccountActivationEmailAsync(
                recipient,
                string.Format(subjectFormat, websiteName),
                string.Format(introductionFormat, websiteName, websiteUrl),
                websiteUrl, websiteName, link));
        }

        private async Task NotifyAlreadyRegisteredAsync(string recipient)
        {
            var (websiteName, _) = Website();
            var login = _links.Login();
            await _mail.DispatchAsync("already-registered", email => email.SendEmailAsync(
                recipient,
                $"Registration attempt at {websiteName}",
                "Someone tried to register with your email address",
                $"Someone, possibly you, tried to create a new account at {websiteName} with this email address. " +
                "You already have an account, so no new account was created and nothing about it changed. " +
                $"To sign in, go to {login}. If you forgot your password, use the \"Forgot password\" link on that page. " +
                "If this was not you, you can ignore this email.",
                websiteName));
        }

        private void CreateStripeCustomerBestEffort(MyHubUserDto user)
        {
            try
            {
                if (!_stripeCustomers.CreateStripeCustomer(user.Id.ToString(), user.UserEmail))
                    _logger.LogError("Email confirmed for user {UserId} but CreateStripeCustomer returned false.", user.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Email confirmed for user {UserId} but CreateStripeCustomer threw.", user.Id);
            }
        }

        private (string WebsiteName, string WebsiteUrl) Website()
            => (_configuration.GetValue<string>("WebsiteName") ?? string.Empty,
                _configuration.GetValue<string>("ClientUrl") ?? string.Empty);
    }
}
