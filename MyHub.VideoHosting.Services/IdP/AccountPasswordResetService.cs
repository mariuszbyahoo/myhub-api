using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <inheritdoc cref="IAccountPasswordResetService"/>
    public sealed class AccountPasswordResetService : IAccountPasswordResetService
    {
        private readonly UserManager<MyHubUser> _userManager;
        private readonly IRefreshTokenService _refreshTokens;

        public AccountPasswordResetService(UserManager<MyHubUser> userManager, IRefreshTokenService refreshTokens)
        {
            _userManager = userManager;
            _refreshTokens = refreshTokens;
        }

        public async Task<IdentityResult> ResetPasswordAsync(Guid userId, string token, string newPassword)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null) return IdentityResult.Failed(_userManager.ErrorDescriber.InvalidToken());

            // Verifies the token first (purpose, expiry, security stamp), then the password policy; rotates the
            // security stamp on success, which also makes this token (and any other outstanding one) unusable.
            var reset = await _userManager.ResetPasswordAsync(user, token, newPassword);
            if (!reset.Succeeded) return reset;

            // Whoever proved ownership of the mailbox gets the account back: clear a brute-force lockout.
            var failures = await _userManager.ResetAccessFailedCountAsync(user);
            if (!failures.Succeeded) return failures;
            var lockout = await _userManager.SetLockoutEndDateAsync(user, null);
            if (!lockout.Succeeded) return lockout;

            // A reset is the user's "sign me out everywhere": no device keeps refreshing with the old session.
            await _refreshTokens.RevokeAllForUser(userId);
            return IdentityResult.Success;
        }
    }
}
