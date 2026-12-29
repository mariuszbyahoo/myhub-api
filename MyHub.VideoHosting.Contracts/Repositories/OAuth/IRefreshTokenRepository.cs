using MyHub.VideoHosting.DTOs.OAuth;

namespace MyHub.VideoHosting.Contracts.Repositories.OAuth
{
    public interface IRefreshTokenRepository
    {
        Task<RefreshTokenDto> SaveRefreshToken(RefreshTokenDto refreshTokenDto);
        Task<RefreshTokenDto[]> GetRefreshTokens(Guid userId);
        /// <summary>The stored row for <paramref name="token"/> in any state (revoked/expired included), or null.</summary>
        Task<RefreshTokenDto?> GetRefreshToken(string? token);
        Task<MyHubUserDto> GetUserByRefreshToken(string? refresh_token);
        Task<bool> IsTokenValid(string refresh_token);
        Task DeleteRefreshToken(RefreshTokenDto refreshToken);
        Task DeleteRefreshTokens(params RefreshTokenDto[] refreshTokens);
        /// <summary>Deletes the user's rows whose absolute expiry has passed (housekeeping at login).</summary>
        Task DeleteExpiredRefreshTokens(Guid userId);
        /// <summary>
        /// Revokes the token <paramref name="presentedTokenId"/> with a concurrency-checked UPDATE and, only if that
        /// won, saves <paramref name="successor"/>. Returns false (and saves nothing) when the presented token was
        /// already revoked, including by a concurrent rotation of the same token.
        /// </summary>
        Task<bool> RotateRefreshToken(Guid presentedTokenId, RefreshTokenDto successor);
        /// <summary>Revokes every token of the family.</summary>
        Task RevokeRefreshTokenFamily(Guid familyId);
        /// <summary>Revokes the whole family of the presented token (logout). No-op for an unknown token.</summary>
        Task RevokeRefreshTokenFamily(string token);
        /// <summary>
        /// KAN-237: revokes every live token of every family of the user (password reset). Rows are kept, revoked,
        /// so a later presentation is still detected as reuse.
        /// KAN-239: with <paramref name="exceptFamilyId"/>, that one family (the current session) is left alive
        /// (password change: sign out every OTHER device).
        /// </summary>
        Task RevokeAllForUser(Guid userId, Guid? exceptFamilyId = null);
    }
}
