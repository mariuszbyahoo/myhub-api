using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <summary>
    /// KAN-235 (RR-API-13): see <see cref="IAccountSignInService"/>. Login algorithm (design §2.2, closes F1 + F4):
    /// <list type="number">
    /// <item>Unknown email → a dummy <see cref="IPasswordHasher{TUser}.VerifyHashedPassword"/> against a fixed hash
    /// (comparable timing), then <see cref="AccountSignInStatus.InvalidCredentials"/>.</item>
    /// <item>Already signed in (Identity application cookie) as the same user → <see cref="AccountSignInStatus.SignedIn"/>
    /// without touching anything (idempotent double submit; replaces <c>SignedInAntiforgeryRecoveryAttribute</c>).</item>
    /// <item><c>SignInManager.PasswordSignInAsync(user, …, lockoutOnFailure: true)</c> — it runs
    /// <c>CheckPasswordSignInAsync</c> with lockout ON and then the framework's 2FA decision (partial cookie
    /// <c>Identity.TwoFactorUserId</c> unless the browser is remembered).</item>
    /// <item>The framework answers <c>NotAllowed</c> for an unconfirmed account BEFORE it verifies the password, so the
    /// password is verified here: correct → <see cref="AccountSignInStatus.EmailNotConfirmed"/>; wrong → counted as a
    /// failure (lockout) and <see cref="AccountSignInStatus.InvalidCredentials"/>. A locked account is always
    /// <see cref="AccountSignInStatus.InvalidCredentials"/>.</item>
    /// </list>
    /// Every rejected attempt goes through <see cref="AccountLockoutAlerts"/>, which alerts on a lockout transition.
    /// </summary>
    public sealed class AccountSignInService : IAccountSignInService
    {
        private static string? s_dummyHash;

        private readonly SignInManager<MyHubUser> _signIn;
        private readonly UserManager<MyHubUser> _users;
        private readonly IPasswordHasher<MyHubUser> _hasher;
        private readonly AccountLockoutAlerts _alerts;
        private readonly TimeProvider _clock;
        private readonly ILogger<AccountSignInService> _logger;

        public AccountSignInService(SignInManager<MyHubUser> signIn, UserManager<MyHubUser> users,
            IPasswordHasher<MyHubUser> hasher, AccountLockoutAlerts alerts, TimeProvider clock, ILogger<AccountSignInService> logger)
        {
            _signIn = signIn;
            _users = users;
            _hasher = hasher;
            _alerts = alerts;
            _clock = clock;
            _logger = logger;
        }

        public async Task<AccountSessionInfo> GetSessionAsync()
        {
            var user = await GetSignedInUserAsync();
            if (user != null) return new AccountSessionInfo(true, user.Email, false, user.EmailConfirmed);
            var pending = await _signIn.GetTwoFactorAuthenticationUserAsync() != null;
            return new AccountSessionInfo(false, null, pending, null);
        }

        public async Task<string?> GetTwoFactorUserIdAsync()
            => (await _signIn.GetTwoFactorAuthenticationUserAsync())?.Id;

        public async Task<AccountSignInStatus> PasswordSignInAsync(string email, string password, bool rememberMe, string? clientIp)
        {
            password ??= string.Empty;
            var normalizedEmail = (email ?? string.Empty).Trim();
            var user = normalizedEmail.Length == 0 ? null : await _users.FindByEmailAsync(normalizedEmail);
            if (user == null)
            {
                DummyVerify(password);
                return AccountSignInStatus.InvalidCredentials;
            }

            var current = await GetSignedInUserAsync();
            if (current != null && string.Equals(current.Id, user.Id, StringComparison.Ordinal))
                return AccountSignInStatus.SignedIn;

            var wasLockedOut = await _users.IsLockedOutAsync(user);
            var result = await _signIn.PasswordSignInAsync(user, password, rememberMe, lockoutOnFailure: true);
            if (result.Succeeded) return await SignedInAsync(user);
            if (result.RequiresTwoFactor) return AccountSignInStatus.TwoFactorRequired;

            if (result.IsNotAllowed && !wasLockedOut)
            {
                if (await _users.CheckPasswordAsync(user, password)) return AccountSignInStatus.EmailNotConfirmed;
                if (_users.SupportsUserLockout) await _users.AccessFailedAsync(user);
            }

            await _alerts.OnRejectedAttemptAsync(user, wasLockedOut, clientIp);
            return AccountSignInStatus.InvalidCredentials;
        }

        public async Task<AccountSignInStatus> TwoFactorSignInAsync(string code, bool rememberMe, bool rememberBrowser, string? clientIp)
        {
            var user = await _signIn.GetTwoFactorAuthenticationUserAsync();
            if (user == null) return AccountSignInStatus.TwoFactorSessionExpired;

            var normalized = (code ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty);
            var wasLockedOut = await _users.IsLockedOutAsync(user);
            var result = await _signIn.TwoFactorAuthenticatorSignInAsync(normalized, rememberMe, rememberBrowser);
            if (result.Succeeded) return await SignedInAsync(user);

            await _alerts.OnRejectedAttemptAsync(user, wasLockedOut, clientIp);
            return AccountSignInStatus.InvalidTwoFactorCode;
        }

        public async Task<AccountSignInStatus> RecoveryCodeSignInAsync(string recoveryCode, string? clientIp)
        {
            var user = await _signIn.GetTwoFactorAuthenticationUserAsync();
            if (user == null) return AccountSignInStatus.TwoFactorSessionExpired;

            var normalized = (recoveryCode ?? string.Empty).Replace(" ", string.Empty);
            var wasLockedOut = await _users.IsLockedOutAsync(user);
            var result = await _signIn.TwoFactorRecoveryCodeSignInAsync(normalized);
            if (result.Succeeded) return await SignedInAsync(user);

            await _alerts.OnRejectedAttemptAsync(user, wasLockedOut, clientIp);
            return AccountSignInStatus.InvalidRecoveryCode;
        }

        /// <summary>
        /// Records the time of a completed interactive sign-in in <see cref="MyHubUser.LastSignInAtUtc"/>. A plain update of
        /// the row: the security stamp is not rotated and no refresh-token family is touched, so other sessions stay valid.
        /// The sign-in has already happened, so a failed write is logged and does not turn it into a failure.
        /// </summary>
        private async Task<AccountSignInStatus> SignedInAsync(MyHubUser user)
        {
            user.LastSignInAtUtc = _clock.GetUtcNow().UtcDateTime;
            var updated = await _users.UpdateAsync(user);
            if (!updated.Succeeded)
                _logger.LogWarning("The sign-in time of user {UserId} was not stored: {Errors}", user.Id,
                    string.Join(", ", updated.Errors.Select(e => e.Code)));
            return AccountSignInStatus.SignedIn;
        }

        private async Task<MyHubUser?> GetSignedInUserAsync()
        {
            var auth = await _signIn.Context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
            if (!auth.Succeeded || auth.Principal == null) return null;
            return await _users.GetUserAsync(auth.Principal);
        }

        /// <summary>Same hashing work as a real password check, so an unknown email is not answered faster.</summary>
        private void DummyVerify(string password)
        {
            var hash = LazyInitializer.EnsureInitialized(ref s_dummyHash,
                () => _hasher.HashPassword(new MyHubUser(), Guid.NewGuid().ToString("N")));
            _hasher.VerifyHashedPassword(new MyHubUser(), hash, password);
        }
    }
}
