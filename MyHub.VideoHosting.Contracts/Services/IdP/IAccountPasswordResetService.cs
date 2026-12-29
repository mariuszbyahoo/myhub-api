using Microsoft.AspNetCore.Identity;

namespace MyHub.VideoHosting.Contracts.Services.IdP
{
    /// <summary>
    /// KAN-237 (RR-API-16, design razor-removal §2.2 "Password reset"): the complete server side of a successful
    /// password reset, as one operation.
    /// </summary>
    public interface IAccountPasswordResetService
    {
        /// <summary>
        /// Resets the password of user <paramref name="userId"/> with the Identity reset <paramref name="token"/>
        /// (already base64url-decoded). On success, and only then: the security stamp rotates (Identity), the failed
        /// access count is reset, any lockout is cleared, and every refresh-token family of the user is revoked.
        /// <para>
        /// Failure results pass Identity's errors through: <c>InvalidToken</c> for a wrong, reused or expired token
        /// (checked BEFORE the password policy), otherwise the password-policy codes (<c>PasswordTooShort</c>, ...).
        /// An unknown <paramref name="userId"/> is reported as <c>InvalidToken</c>.
        /// </para>
        /// </summary>
        Task<IdentityResult> ResetPasswordAsync(Guid userId, string token, string newPassword);
    }
}
