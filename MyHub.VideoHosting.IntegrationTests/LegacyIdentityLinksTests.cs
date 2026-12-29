using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-251 (RR-API-31): links in emails sent before the Razor pages were removed. Delete together with
    // LegacyIdentityLinksController in KAN-254 (RR-API-32).
    [Collection("app")]
    public class LegacyIdentityLinksTests
    {
        private readonly AppFixture _app;
        public LegacyIdentityLinksTests(AppFixture app) => _app = app;

        private async Task<HttpResponseMessage> Get(string path, string accept = "text/html,application/xhtml+xml,*/*;q=0.8")
        {
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Accept.ParseAdd(accept);
            return await client.SendAsync(req);
        }

        [Theory]
        // Activation links: the older ones also carry returnUrl, which is dropped wherever it stands.
        [InlineData("/Identity/Account/ConfirmEmail?userId=u-1&code=Q2Y_x-9", "/account/confirm-email?userId=u-1&code=Q2Y_x-9")]
        [InlineData("/Identity/Account/ConfirmEmail?userId=u-1&code=Q2Y_x-9&returnUrl=%2Fauth%2Fauthorize%3Fstate%3Da%26code%3Db", "/account/confirm-email?userId=u-1&code=Q2Y_x-9")]
        [InlineData("/identity/account/confirmemail?returnUrl=https%3A%2F%2Fevil.example&userId=u-1&code=Q2Y_x-9", "/account/confirm-email?userId=u-1&code=Q2Y_x-9")]
        [InlineData("/Identity/Account/ResetPassword?code=Q2Y_x-9", "/account/reset-password?code=Q2Y_x-9")]
        [InlineData("/identity/Account/ResetPassword?code=Q2Y_x-9", "/account/reset-password?code=Q2Y_x-9")]
        // The address keeps its '+' (an unescaped one would reach the SPA as a space).
        [InlineData("/Identity/Account/ConfirmEmailChange?userId=u-1&email=x%2By%40example.com&code=Q2Y_x-9", "/account/confirm-email-change?userId=u-1&email=x%2By%40example.com&code=Q2Y_x-9")]
        [InlineData("/identity/account/confirmemailchange?userId=u-1&email=x%2By%40example.com&code=Q2Y_x-9", "/account/confirm-email-change?userId=u-1&email=x%2By%40example.com&code=Q2Y_x-9")]
        // A truncated link still lands on the SPA screen, which reports it as invalid.
        [InlineData("/Identity/Account/ConfirmEmail", "/account/confirm-email?userId=&code=")]
        public async Task Old_email_link_redirects_to_its_spa_route(string oldLink, string spaRoute)
        {
            var res = await Get(oldLink);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(AppFixture.SpaBase + spaRoute, res.Headers.Location!.OriginalString);
            Assert.True(res.Headers.CacheControl?.NoStore);
        }

        [Theory]
        [InlineData("/Identity/Account/Login")]
        [InlineData("/Identity/Account/ConfirmEmail/extra?userId=u-1&code=c")]
        [InlineData("/Identity/ConfirmEmail?userId=u-1&code=c")]
        [InlineData("/identity/no-such-page")]
        public async Task Other_identity_paths_keep_the_normal_404_handling(string path)
        {
            var browser = await Get(path);
            Assert.Equal(HttpStatusCode.Redirect, browser.StatusCode);
            Assert.Equal($"{AppFixture.SpaBase}/error?status=404", browser.Headers.Location!.OriginalString);

            var fetch = await Get(path, "application/json");
            Assert.Equal(HttpStatusCode.NotFound, fetch.StatusCode);
            Assert.Equal("application/problem+json", fetch.Content.Headers.ContentType?.MediaType);
        }
    }
}
