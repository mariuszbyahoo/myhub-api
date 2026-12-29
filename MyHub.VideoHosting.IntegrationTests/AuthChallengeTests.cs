using System.Net;

namespace MyHub.VideoHosting.IntegrationTests
{
    // The cookie challenge must return a raw 401 to an XHR/fetch caller (Accept: application/json), NOT a redirect:
    // only a clean 401 lets the SPA's silent-refresh-and-retry fire. A browser navigation goes to the SPA's /login
    // (RR-API-22). ConfigureApplicationCookie + CookieChallengeRedirects encode this.
    [Collection("app")]
    public class AuthChallengeTests
    {
        private readonly AppFixture _app;
        public AuthChallengeTests(AppFixture app) => _app = app;

        /// <summary>A GET endpoint behind the Identity application cookie scheme.</summary>
        public const string CookieProtectedPath = "/Processing/7d0f8a5e-3c1b-4b52-9a53-0f7d1c2e4a11";

        [Fact]
        public async Task Cookie_challenge_is_401_for_xhr_not_a_redirect()
        {
            using var client = _app.CreateClient(allowAutoRedirect: false);
            var req = new HttpRequestMessage(HttpMethod.Get, CookieProtectedPath);
            req.Headers.Accept.ParseAdd("application/json");
            var res = await client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Null(res.Headers.Location);
        }

        [Fact]
        public async Task Html_navigation_redirects_to_the_spa_login_landing()
        {
            using var client = _app.CreateClient(allowAutoRedirect: false);
            var req = new HttpRequestMessage(HttpMethod.Get, CookieProtectedPath);
            req.Headers.Accept.ParseAdd("text/html");
            var res = await client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(AppFixture.SpaBase + "/login", res.Headers.Location!.ToString());
        }
    }
}
