using MyHub.VideoHosting.DTOs.OAuth;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services.OAuth
{
    public interface IRefreshTokenService
    {
        /// <summary>Login: starts a NEW rotation family. The user's other families (devices) stay alive.</summary>
        Task<RefreshTokenDto> GetNewRefreshToken(Guid userId);
        /// <summary>
        /// Refresh: revokes only the presented token and issues its successor in the same family, with the
        /// family's original absolute expiry (no sliding). Presenting an already-rotated/revoked token revokes
        /// the whole family (RFC 9700 §4.14.2).
        /// </summary>
        Task<RefreshTokenRotationResult> RotateRefreshToken(string? presentedToken);
        Task<MyHubUserDto> GetUserByRefreshToken(string? refresh_token);
        Task<bool> IsTokenValid(string refresh_token);
        /// <summary>Logout: revokes the whole family of the presented token.</summary>
        Task RevokeRefreshTokenFamily(string refreshToken);
        /// <summary>
        /// KAN-237 (password reset): revokes ALL refresh-token families of the user, i.e. signs every device out of
        /// the refresh flow. A presented revoked token is then rejected by <see cref="RotateRefreshToken"/>.
        /// </summary>
        Task RevokeAllForUser(Guid userId);
        /// <summary>
        /// KAN-239 (password change): revokes every refresh-token family of the user EXCEPT the one of
        /// <paramref name="currentRefreshToken"/> (the device that changed the password stays signed in). A missing,
        /// unknown or another user's token keeps nothing alive, i.e. every family of the user is revoked.
        /// </summary>
        Task RevokeOtherFamilies(Guid userId, string? currentRefreshToken);
        Task DeleteIssuedRefreshTokens(Guid userId);
    }
}
