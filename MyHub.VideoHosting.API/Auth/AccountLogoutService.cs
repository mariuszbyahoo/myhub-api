using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// KAN-235 (design §2.4): the one logout implementation, shared by <c>POST /account/logout</c>,
    /// <c>POST /auth/logout</c> and account deletion.
    /// <list type="number">
    /// <item>signs out every Identity cookie (application, external, partial 2FA);</item>
    /// <item>revokes the presented <c>ltrt</c>'s whole refresh-token family (KAN-152: this session only, other
    /// devices keep theirs) and deletes <c>ltrt</c>;</item>
    /// <item>deletes <c>stac</c>.</item>
    /// </list>
    /// The "remember this browser" 2FA cookie is deliberately kept (that is what forget-browser is for).
    /// </summary>
    public interface IAccountLogoutService
    {
        /// <summary>Logs the current request out.</summary>
        Task LogoutAsync(HttpContext httpContext);
    }

    public sealed class AccountLogoutService : IAccountLogoutService
    {
        public const string AccessTokenCookie = "stac";
        public const string RefreshTokenCookie = "ltrt";

        private readonly IMyHubSignInManager _signInManager;
        private readonly IRefreshTokenService _refreshTokens;
        private readonly ILogger<AccountLogoutService> _logger;

        public AccountLogoutService(IMyHubSignInManager signInManager, IRefreshTokenService refreshTokens, ILogger<AccountLogoutService> logger)
        {
            _signInManager = signInManager;
            _refreshTokens = refreshTokens;
            _logger = logger;
        }

        public async Task LogoutAsync(HttpContext httpContext)
        {
            var request = httpContext.Request;

            await _signInManager.SignOutAsync();

            // A delete must carry the attributes the cookies were issued with.
            var tokenCookieOptions = TokenCookies.Options();
            if (request.Cookies.TryGetValue(RefreshTokenCookie, out var refreshToken))
            {
                if (!string.IsNullOrEmpty(refreshToken))
                    await _refreshTokens.RevokeRefreshTokenFamily(refreshToken);
                httpContext.Response.Cookies.Delete(RefreshTokenCookie, tokenCookieOptions);
            }
            if (request.Cookies.ContainsKey(AccessTokenCookie))
                httpContext.Response.Cookies.Delete(AccessTokenCookie, tokenCookieOptions);

            _logger.LogInformation("User logged out.");
        }
    }
}
