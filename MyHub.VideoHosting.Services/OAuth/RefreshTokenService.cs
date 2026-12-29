using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;

namespace MyHub.VideoHosting.Services.OAuth
{
    // Refresh-token rotation per RFC 9700 §4.14.2 (KAN-152):
    // - a login starts a new family; families of other devices are untouched;
    // - a refresh revokes only the presented token and issues its successor in the same family;
    // - presenting a token that is already revoked (rotated or logged out) revokes the whole family;
    // - the family keeps the absolute expiry of its first token (8 h, no sliding).
    // No grace window: the loser of two concurrent refreshes of one token is treated as reuse and the family is
    // revoked, so clients must single-flight their refresh.
    public class RefreshTokenService : IRefreshTokenService
    {
        private readonly IRefreshTokenRepository _refreshTokenRepository;
        private readonly IJWTGenerator _jwtGenerator;

        public RefreshTokenService(IRefreshTokenRepository refreshTokenRepository, IJWTGenerator jwtGenerator)
        {
            _refreshTokenRepository = refreshTokenRepository;
            _jwtGenerator = jwtGenerator;
        }

        public async Task<RefreshTokenDto> GetNewRefreshToken(Guid userId)
        {
            // Housekeeping only: rows past their absolute expiry are useless, even for reuse detection.
            await _refreshTokenRepository.DeleteExpiredRefreshTokens(userId);

            var refreshToken = _jwtGenerator.GenerateRefreshToken(userId);
            refreshToken.FamilyId = Guid.NewGuid(); // a login starts a new family
            return await _refreshTokenRepository.SaveRefreshToken(refreshToken);
        }

        public async Task<RefreshTokenRotationResult> RotateRefreshToken(string? presentedToken)
        {
            var current = await _refreshTokenRepository.GetRefreshToken(presentedToken);
            if (current == null || current.ExpirationDate <= DateTime.UtcNow)
                return new RefreshTokenRotationResult(RefreshTokenRotationOutcome.Invalid);

            if (current.IsRevoked)
            {
                await _refreshTokenRepository.RevokeRefreshTokenFamily(current.FamilyId);
                return new RefreshTokenRotationResult(RefreshTokenRotationOutcome.ReuseDetected);
            }

            var successor = _jwtGenerator.GenerateRefreshToken(current.UserId);
            successor.FamilyId = current.FamilyId;
            successor.ExpirationDate = current.ExpirationDate; // no sliding beyond the family's original expiry

            if (!await _refreshTokenRepository.RotateRefreshToken(current.Id, successor))
            {
                // A concurrent request rotated the same token first: indistinguishable from a replay.
                await _refreshTokenRepository.RevokeRefreshTokenFamily(current.FamilyId);
                return new RefreshTokenRotationResult(RefreshTokenRotationOutcome.ReuseDetected);
            }

            return new RefreshTokenRotationResult(RefreshTokenRotationOutcome.Rotated, successor);
        }

        public async Task DeleteIssuedRefreshTokens(Guid userId)
        {
            var existingRefreshTokens = await _refreshTokenRepository.GetRefreshTokens(userId);
            if (existingRefreshTokens != null && existingRefreshTokens.Length > 0)
            {
                await _refreshTokenRepository.DeleteRefreshTokens(existingRefreshTokens);
            }
        }

        public async Task<MyHubUserDto> GetUserByRefreshToken(string? refresh_token)
        {
            var res = await _refreshTokenRepository.GetUserByRefreshToken(refresh_token);
            return res;
        }

        public async Task<bool> IsTokenValid(string refresh_token)
        {
            var res = await _refreshTokenRepository.IsTokenValid(refresh_token);
            return res;
        }

        public async Task RevokeRefreshTokenFamily(string refreshToken)
        {
            await _refreshTokenRepository.RevokeRefreshTokenFamily(refreshToken);
        }

        public Task RevokeAllForUser(Guid userId) => _refreshTokenRepository.RevokeAllForUser(userId);

        public async Task RevokeOtherFamilies(Guid userId, string? currentRefreshToken)
        {
            var current = await _refreshTokenRepository.GetRefreshToken(currentRefreshToken);
            var keep = current != null && current.UserId == userId && !current.IsRevoked ? current.FamilyId : (Guid?)null;
            await _refreshTokenRepository.RevokeAllForUser(userId, keep);
        }
    }
}
