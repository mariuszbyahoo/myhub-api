using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-235 (RR-API-13, design razor-removal §2.2 "Sign-in"): session, login, 2FA, recovery code and logout as JSON.
    /// No token is ever returned (no ROPC): tokens only via <c>/auth/authorize</c> → code → <c>/auth/token</c> + PKCE.
    /// <c>next</c> is null unless a valid <c>loginChallenge</c> is sent (KAN-238 / RR-API-14, design §2.4): then it is
    /// the absolute <c>{ApiUrl}/auth/authorize?...</c> URL rebuilt from the challenge payload.
    /// Route-group rules (flag, CSRF, JSON-only, no-store, ProblemDetails) come from <see cref="AccountApiControllerBase"/>.
    /// </summary>
    [Route("account")]
    public sealed class AccountSignInController : AccountApiControllerBase
    {
        public const string SignedIn = "signed_in";
        public const string TwoFactorRequired = "two_factor_required";

        public sealed record LoginRequest([Required] string? Email, [Required] string? Password, bool RememberMe, string? LoginChallenge);
        public sealed record TwoFactorRequest([Required] string? Code, bool RememberMe, bool RememberBrowser, string? LoginChallenge);
        public sealed record RecoveryRequest([Required] string? RecoveryCode, string? LoginChallenge);

        public sealed record SignInResponse(string Status, string? Next);

        public sealed record TwoFactorRequiredResponse(string Status);

        public sealed record SessionResponse(
            bool Authenticated,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email,
            bool TwoFactorPending,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? EmailConfirmed);

        private readonly IAccountSignInService _signIn;
        private readonly IAccountLogoutService _logout;
        private readonly AccountKeyRateLimiter _keyLimiter;
        private readonly ILoginChallengeService _challenges;

        public AccountSignInController(IAccountSignInService signIn, IAccountLogoutService logout, AccountKeyRateLimiter keyLimiter,
            ILoginChallengeService challenges)
        {
            _signIn = signIn;
            _logout = logout;
            _keyLimiter = keyLimiter;
            _challenges = challenges;
        }

        /// <summary>GET /account/session → 200 <c>{authenticated, email?, twoFactorPending, emailConfirmed?}</c>.</summary>
        [HttpGet("session")]
        [EnableRateLimiting(RateLimitingExtensions.AccountSession)]
        public async Task<IActionResult> Session()
        {
            var session = await _signIn.GetSessionAsync();
            return Ok(new SessionResponse(session.Authenticated, session.Email, session.TwoFactorPending, session.EmailConfirmed));
        }

        /// <summary>
        /// POST /account/login → 200 <c>signed_in</c> | 200 <c>two_factor_required</c> | 401 <c>invalid_credentials</c>
        /// (unknown email, wrong password, locked out: identical body) | 403 <c>email_not_confirmed</c> (only after the
        /// password verified) | 429.
        /// </summary>
        [HttpPost("login")]
        [EnableRateLimiting(RateLimitingExtensions.AccountLogin)]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            if (!_keyLimiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, request.Email, out var retryAfter))
                return RateLimited(retryAfter);

            var (next, invalidChallenge) = await ResolveChallengeAsync(request.LoginChallenge);
            if (invalidChallenge != null) return invalidChallenge;

            var status = await _signIn.PasswordSignInAsync(request.Email!, request.Password!, request.RememberMe, ClientIp());
            return status switch
            {
                AccountSignInStatus.SignedIn => Ok(new SignInResponse(SignedIn, next)),
                AccountSignInStatus.TwoFactorRequired => Ok(new TwoFactorRequiredResponse(TwoFactorRequired)),
                AccountSignInStatus.EmailNotConfirmed => AccountProblem(StatusCodes.Status403Forbidden,
                    AccountErrorCodes.EmailNotConfirmed, "The email address is not confirmed."),
                _ => InvalidCredentials(),
            };
        }

        /// <summary>
        /// POST /account/login/2fa → 200 <c>signed_in</c> | 401 <c>invalid_two_factor_code</c> (wrong code or locked out)
        /// | 401 <c>two_factor_session_expired</c> | 429.
        /// </summary>
        [HttpPost("login/2fa")]
        [EnableRateLimiting(RateLimitingExtensions.Account2fa)]
        public async Task<IActionResult> TwoFactor([FromBody] TwoFactorRequest request)
        {
            var limited = await AcquireTwoFactorUserPermitAsync();
            if (limited != null) return limited;

            var (next, invalidChallenge) = await ResolveChallengeAsync(request.LoginChallenge);
            if (invalidChallenge != null) return invalidChallenge;

            var status = await _signIn.TwoFactorSignInAsync(request.Code!, request.RememberMe, request.RememberBrowser, ClientIp());
            return SecondStepResult(status, next);
        }

        /// <summary>
        /// POST /account/login/recovery → 200 <c>signed_in</c> | 401 <c>invalid_recovery_code</c> (wrong, used, or locked
        /// out) | 401 <c>two_factor_session_expired</c> | 429.
        /// </summary>
        [HttpPost("login/recovery")]
        [EnableRateLimiting(RateLimitingExtensions.Account2fa)]
        public async Task<IActionResult> Recovery([FromBody] RecoveryRequest request)
        {
            var limited = await AcquireTwoFactorUserPermitAsync();
            if (limited != null) return limited;

            var (next, invalidChallenge) = await ResolveChallengeAsync(request.LoginChallenge);
            if (invalidChallenge != null) return invalidChallenge;

            var status = await _signIn.RecoveryCodeSignInAsync(request.RecoveryCode!, ClientIp());
            return SecondStepResult(status, next);
        }

        /// <summary>POST /account/logout {} → 204: Identity cookies signed out, ltrt family revoked, stac/ltrt deleted.</summary>
        [HttpPost("logout")]
        [EnableRateLimiting(RateLimitingExtensions.AccountLogout)]
        public async Task<IActionResult> Logout()
        {
            await _logout.LogoutAsync(HttpContext);
            return NoContent();
        }

        /// <summary>
        /// Per partial-auth user limit (<see cref="RateLimitingExtensions.Account2faPerUser"/>). No partial cookie →
        /// 401 <c>two_factor_session_expired</c> before any code is looked at.
        /// </summary>
        private async Task<IActionResult?> AcquireTwoFactorUserPermitAsync()
        {
            var userId = await _signIn.GetTwoFactorUserIdAsync();
            if (userId == null) return TwoFactorSessionExpired();
            return _keyLimiter.TryAcquireForUser(RateLimitingExtensions.Account2faPerUser, userId, out var retryAfter)
                ? null
                : RateLimited(retryAfter);
        }

        /// <summary>
        /// KAN-238 (RR-API-14): no challenge → <c>next</c> null (the SPA starts its own <c>login()</c>). With one, it is
        /// unprotected and re-validated against the DB BEFORE any credential is checked, so an invalid challenge never
        /// leaves a half-finished sign-in (no session, no consumed 2FA/recovery code): 400 <c>login_challenge_invalid</c>
        /// and the SPA restarts <c>login()</c>. <c>next</c> is built server-side from the payload only.
        /// </summary>
        private async Task<(string? Next, IActionResult? Invalid)> ResolveChallengeAsync(string? loginChallenge)
        {
            if (string.IsNullOrEmpty(loginChallenge)) return (null, null);
            var next = await _challenges.ResolveNextAsync(loginChallenge);
            return next != null
                ? (next, null)
                : (null, AccountProblem(StatusCodes.Status400BadRequest, AccountErrorCodes.LoginChallengeInvalid,
                    "The sign-in request expired or is invalid. Start again."));
        }

        private IActionResult SecondStepResult(AccountSignInStatus status, string? next) => status switch
        {
            AccountSignInStatus.SignedIn => Ok(new SignInResponse(SignedIn, next)),
            AccountSignInStatus.TwoFactorSessionExpired => TwoFactorSessionExpired(),
            AccountSignInStatus.InvalidRecoveryCode => AccountProblem(StatusCodes.Status401Unauthorized,
                AccountErrorCodes.InvalidRecoveryCode, "The recovery code is invalid."),
            _ => AccountProblem(StatusCodes.Status401Unauthorized,
                AccountErrorCodes.InvalidTwoFactorCode, "The authenticator code is invalid."),
        };

        private IActionResult InvalidCredentials() => AccountProblem(StatusCodes.Status401Unauthorized,
            AccountErrorCodes.InvalidCredentials, "Invalid email or password.");

        private IActionResult TwoFactorSessionExpired() => AccountProblem(StatusCodes.Status401Unauthorized,
            AccountErrorCodes.TwoFactorSessionExpired, "The sign-in session expired. Sign in again.");

        private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();
    }
}
