using Microsoft.AspNetCore.Identity;

namespace MyHub.VideoHosting.Contracts.Services.IdP
{
    /// <summary><c>GET /account/manage/profile</c>.</summary>
    public sealed record AccountProfileInfo(string Email, bool EmailConfirmed, string? PhoneNumber, bool HasPassword, bool TwoFactorEnabled);

    /// <summary><c>GET /account/manage/2fa</c>.</summary>
    public sealed record AccountTwoFactorInfo(bool Enabled, int RecoveryCodesLeft, bool BrowserRemembered);

    /// <summary>What an authenticator app needs to enrol: the formatted shared key and the <c>otpauth://</c> URI.</summary>
    public sealed record AuthenticatorSetupInfo(string SharedKey, string AuthenticatorUri);

    /// <summary>Outcome of <see cref="IAccountManageService.VerifyAuthenticatorAsync"/>.</summary>
    public sealed record AuthenticatorVerification(bool Valid, IReadOnlyList<string>? RecoveryCodes);

    /// <summary>
    /// KAN-239 (RR-API-17, design razor-removal §2.2 "Account management"): the Identity side of the
    /// <c>/account/manage/*</c> JSON endpoints, for the user of the Identity application cookie. Every method takes
    /// the server-trusted user id resolved by <see cref="GetSignedInUserIdAsync"/>, never a client-supplied one.
    /// </summary>
    public interface IAccountManageService
    {
        /// <summary>
        /// The user id of a valid Identity application cookie whose user still exists (security stamp validated by the
        /// cookie handler), else null.
        /// </summary>
        Task<string?> GetSignedInUserIdAsync();

        Task<AccountProfileInfo?> GetProfileAsync(string userId);

        /// <summary>Sets (or, for null/blank, clears) the phone number and refreshes the sign-in cookie.</summary>
        Task<IdentityResult> SetPhoneNumberAsync(string userId, string? phoneNumber);

        /// <summary>
        /// Step-up check of <paramref name="password"/>. A locked-out account is always refused (also with the right
        /// password). A wrong password counts toward lockout exactly like a failed sign-in, including the lockout
        /// notifications and the admin alert (A3). A success resets the failure count.
        /// </summary>
        Task<bool> VerifyCurrentPasswordAsync(string userId, string password, string? clientIp);

        /// <summary>
        /// Changes the password (the current one is verified again by Identity), refreshes this sign-in cookie and
        /// revokes every refresh-token family of the user except the one of <paramref name="currentRefreshToken"/>.
        /// </summary>
        Task<IdentityResult> ChangePasswordAsync(string userId, string currentPassword, string newPassword, string? currentRefreshToken);

        Task<AccountTwoFactorInfo> GetTwoFactorAsync(string userId);

        /// <summary>
        /// Returns the user's authenticator key, creating one only when none exists. Never resets an existing key,
        /// so an enabled 2FA keeps working.
        /// </summary>
        Task<AuthenticatorSetupInfo> GetOrCreateAuthenticatorAsync(string userId, string issuer);

        /// <summary>
        /// Verifies a TOTP code against the user's authenticator key; on success enables 2FA and, only when the user
        /// has no recovery codes left, generates and returns a new set (the only time they are ever returned).
        /// </summary>
        Task<AuthenticatorVerification> VerifyAuthenticatorAsync(string userId, string code);

        Task DisableTwoFactorAsync(string userId);

        /// <summary>Disables 2FA, replaces the authenticator key and refreshes the sign-in cookie.</summary>
        Task ResetAuthenticatorAsync(string userId);

        /// <summary>A new set of recovery codes (the old ones stop working), or null when 2FA is not enabled.</summary>
        Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(string userId);

        /// <summary>Deletes the "remember this browser" 2FA cookie.</summary>
        Task ForgetBrowserAsync();

        /// <summary>
        /// Applies an emailed change-email token: email and user name both become <paramref name="newEmail"/>. The
        /// sign-in cookie is refreshed only when the current request is signed in as that same user.
        /// </summary>
        Task<IdentityResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token);
    }
}
