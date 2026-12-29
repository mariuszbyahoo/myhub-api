using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <summary>
    /// KAN-239 (RR-API-17): see <see cref="IAccountManageService"/>. Ports the logic of the Identity
    /// <c>Account/Manage/*</c> Razor pages (Index, ChangePassword, EnableAuthenticator, Disable2fa, ResetAuthenticator,
    /// GenerateRecoveryCodes, TwoFactorAuthentication) and <c>ConfirmEmailChange</c>, plus the step-up password check
    /// that design §2.2 adds in front of the sensitive operations.
    /// </summary>
    public sealed class AccountManageService : IAccountManageService
    {
        public const int RecoveryCodeCount = 10;
        private const string AuthenticatorUriFormat = "otpauth://totp/{0}:{1}?secret={2}&issuer={0}&digits=6";

        private readonly SignInManager<MyHubUser> _signIn;
        private readonly UserManager<MyHubUser> _users;
        private readonly IRefreshTokenService _refreshTokens;
        private readonly AccountLockoutAlerts _alerts;

        public AccountManageService(SignInManager<MyHubUser> signIn, UserManager<MyHubUser> users,
            IRefreshTokenService refreshTokens, AccountLockoutAlerts alerts)
        {
            _signIn = signIn;
            _users = users;
            _refreshTokens = refreshTokens;
            _alerts = alerts;
        }

        public async Task<string?> GetSignedInUserIdAsync()
        {
            var auth = await _signIn.Context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
            if (!auth.Succeeded || auth.Principal == null) return null;
            return (await _users.GetUserAsync(auth.Principal))?.Id;
        }

        public async Task<AccountProfileInfo?> GetProfileAsync(string userId)
        {
            var user = await _users.FindByIdAsync(userId);
            if (user == null) return null;
            return new AccountProfileInfo(
                user.Email ?? string.Empty,
                user.EmailConfirmed,
                user.PhoneNumber,
                await _users.HasPasswordAsync(user),
                await _users.GetTwoFactorEnabledAsync(user));
        }

        public async Task<IdentityResult> SetPhoneNumberAsync(string userId, string? phoneNumber)
        {
            var user = await RequireUserAsync(userId);
            var normalized = string.IsNullOrWhiteSpace(phoneNumber) ? null : phoneNumber.Trim();
            if (string.Equals(user.PhoneNumber, normalized, StringComparison.Ordinal)) return IdentityResult.Success;

            var result = await _users.SetPhoneNumberAsync(user, normalized);
            if (result.Succeeded) await _signIn.RefreshSignInAsync(user);
            return result;
        }

        public async Task<bool> VerifyCurrentPasswordAsync(string userId, string password, string? clientIp)
        {
            var user = await RequireUserAsync(userId);
            var wasLockedOut = await _users.IsLockedOutAsync(user);
            if (wasLockedOut) return false;

            if (await _users.CheckPasswordAsync(user, password ?? string.Empty))
            {
                if (await _users.GetAccessFailedCountAsync(user) > 0) await _users.ResetAccessFailedCountAsync(user);
                return true;
            }

            if (_users.SupportsUserLockout) await _users.AccessFailedAsync(user);
            await _alerts.OnRejectedAttemptAsync(user, wasLockedOut, clientIp);
            return false;
        }

        public async Task<IdentityResult> ChangePasswordAsync(string userId, string currentPassword, string newPassword, string? currentRefreshToken)
        {
            var user = await RequireUserAsync(userId);
            var result = await _users.ChangePasswordAsync(user, currentPassword, newPassword);
            if (!result.Succeeded) return result;

            // The security stamp rotated: re-issue this browser's cookie so it survives stamp validation.
            await _signIn.RefreshSignInAsync(user);
            // Every other device leaves the refresh flow; this one keeps its session.
            await _refreshTokens.RevokeOtherFamilies(Guid.Parse(user.Id), currentRefreshToken);
            return result;
        }

        public async Task<AccountTwoFactorInfo> GetTwoFactorAsync(string userId)
        {
            var user = await RequireUserAsync(userId);
            return new AccountTwoFactorInfo(
                await _users.GetTwoFactorEnabledAsync(user),
                await _users.CountRecoveryCodesAsync(user),
                await _signIn.IsTwoFactorClientRememberedAsync(user));
        }

        public async Task<AuthenticatorSetupInfo> GetOrCreateAuthenticatorAsync(string userId, string issuer)
        {
            var user = await RequireUserAsync(userId);
            var key = await _users.GetAuthenticatorKeyAsync(user);
            if (string.IsNullOrEmpty(key))
            {
                // Only when the user has no key at all: an existing key (enabled 2FA or a pending setup) is never reset.
                var reset = await _users.ResetAuthenticatorKeyAsync(user);
                if (!reset.Succeeded) throw new InvalidOperationException("Could not create an authenticator key.");
                key = await _users.GetAuthenticatorKeyAsync(user)
                      ?? throw new InvalidOperationException("Could not create an authenticator key.");
            }

            return new AuthenticatorSetupInfo(FormatKey(key), AuthenticatorUri(issuer, user.Email ?? string.Empty, key));
        }

        public async Task<AuthenticatorVerification> VerifyAuthenticatorAsync(string userId, string code)
        {
            var user = await RequireUserAsync(userId);
            if (string.IsNullOrEmpty(await _users.GetAuthenticatorKeyAsync(user)))
                return new AuthenticatorVerification(false, null);

            var normalized = (code ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty);
            var valid = await _users.VerifyTwoFactorTokenAsync(user, _users.Options.Tokens.AuthenticatorTokenProvider, normalized);
            if (!valid) return new AuthenticatorVerification(false, null);

            await _users.SetTwoFactorEnabledAsync(user, true);
            if (await _users.CountRecoveryCodesAsync(user) != 0) return new AuthenticatorVerification(true, null);

            var codes = await _users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
            return new AuthenticatorVerification(true, codes?.ToArray());
        }

        public async Task DisableTwoFactorAsync(string userId)
        {
            var user = await RequireUserAsync(userId);
            var result = await _users.SetTwoFactorEnabledAsync(user, false);
            if (!result.Succeeded) throw new InvalidOperationException("Unexpected error occurred disabling 2FA.");
        }

        public async Task ResetAuthenticatorAsync(string userId)
        {
            var user = await RequireUserAsync(userId);
            var disabled = await _users.SetTwoFactorEnabledAsync(user, false);
            if (!disabled.Succeeded) throw new InvalidOperationException("Unexpected error occurred disabling 2FA.");
            var reset = await _users.ResetAuthenticatorKeyAsync(user);
            if (!reset.Succeeded) throw new InvalidOperationException("Unexpected error occurred resetting the authenticator key.");
            await _signIn.RefreshSignInAsync(user);
        }

        public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(string userId)
        {
            var user = await RequireUserAsync(userId);
            if (!await _users.GetTwoFactorEnabledAsync(user)) return null;
            var codes = await _users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
            return codes?.ToArray() ?? Array.Empty<string>();
        }

        public Task ForgetBrowserAsync() => _signIn.ForgetTwoFactorClientAsync();

        public async Task<IdentityResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token)
        {
            var user = await _users.FindByIdAsync(userId);
            if (user == null) return IdentityResult.Failed(_users.ErrorDescriber.InvalidToken());

            // Identity does not require unique emails here, so an address that is another account's email is refused
            // explicitly; another account's user name is refused by the user validator in the update below.
            var normalizedEmail = _users.NormalizeEmail(newEmail);
            if (await _users.Users.AnyAsync(u => u.Id != user.Id && u.NormalizedEmail == normalizedEmail))
                return IdentityResult.Failed(_users.ErrorDescriber.DuplicateEmail(newEmail));

            // Email and user name are one and the same in this app. The user name is set on the entity first, so the
            // single update inside ChangeEmailAsync validates and stores both values together: both change or neither.
            // On any failure the tracked entity gets its previous values back, so a later save in the scope cannot
            // write a half-applied change either.
            var before = (user.UserName, user.NormalizedUserName, user.Email, user.NormalizedEmail, user.EmailConfirmed,
                user.SecurityStamp, user.ConcurrencyStamp);
            var changed = IdentityResult.Failed();
            try
            {
                user.UserName = newEmail;
                changed = await _users.ChangeEmailAsync(user, newEmail, token);
            }
            finally
            {
                if (!changed.Succeeded)
                    (user.UserName, user.NormalizedUserName, user.Email, user.NormalizedEmail, user.EmailConfirmed,
                        user.SecurityStamp, user.ConcurrencyStamp) = before;
            }
            if (!changed.Succeeded) return changed;

            // The link is opened anonymously, possibly in another browser: never sign anyone in here, only refresh the
            // cookie of a browser that is already signed in as this user (its security stamp just rotated).
            if (string.Equals(await GetSignedInUserIdAsync(), user.Id, StringComparison.Ordinal))
                await _signIn.RefreshSignInAsync(user);
            return changed;
        }

        private async Task<MyHubUser> RequireUserAsync(string userId)
            => await _users.FindByIdAsync(userId) ?? throw new InvalidOperationException($"User '{userId}' not found.");

        /// <summary>Groups of 4, lower case, as the Identity UI shows it.</summary>
        public static string FormatKey(string unformattedKey)
        {
            var result = new StringBuilder();
            var position = 0;
            while (position + 4 < unformattedKey.Length)
            {
                result.Append(unformattedKey.AsSpan(position, 4)).Append(' ');
                position += 4;
            }
            if (position < unformattedKey.Length) result.Append(unformattedKey.AsSpan(position));
            return result.ToString().ToLowerInvariant();
        }

        public static string AuthenticatorUri(string issuer, string email, string unformattedKey)
            => string.Format(CultureInfo.InvariantCulture, AuthenticatorUriFormat,
                UrlEncoder.Default.Encode(issuer), UrlEncoder.Default.Encode(email), unformattedKey);
    }
}
