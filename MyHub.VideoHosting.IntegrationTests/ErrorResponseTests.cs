using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // RR-API-21: what an error response looks like to a browser navigation and to a fetch, through the real app.
    [Collection("app")]
    public class ErrorResponseTests
    {
        private readonly AppFixture _app;
        public ErrorResponseTests(AppFixture app) => _app = app;

        private HttpClient NewClient() => _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

        private const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        private const string FetchAccept = "application/json, text/plain, */*";

        private static HttpRequestMessage Request(HttpMethod method, string path, string accept)
        {
            var req = new HttpRequestMessage(method, path);
            req.Headers.Accept.ParseAdd(accept);
            return req;
        }

        private static async Task AssertProblem(HttpResponseMessage res, HttpStatusCode expected)
        {
            Assert.Equal(expected, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            var body = await res.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(body));
            using var json = JsonDocument.Parse(body);
            Assert.Equal((int)expected, json.RootElement.GetProperty("status").GetInt32());
        }

        [Fact]
        public async Task Browser_navigation_to_an_unknown_api_path_redirects_to_the_spa_error_route()
        {
            using var client = NewClient();

            var res = await client.SendAsync(Request(HttpMethod.Get, "/api/no-such-endpoint", BrowserAccept));

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal($"{AppFixture.SpaBase}/error?status=404", res.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task Xhr_to_an_unknown_api_path_gets_problem_json_404()
        {
            using var client = NewClient();

            await AssertProblem(await client.SendAsync(Request(HttpMethod.Get, "/api/no-such-endpoint", FetchAccept)), HttpStatusCode.NotFound);
        }

        [Fact]
        public async Task Xhr_cookie_challenge_is_a_typed_401_not_a_redirect()
        {
            using var client = NewClient();

            await AssertProblem(await client.SendAsync(Request(HttpMethod.Get, AuthChallengeTests.CookieProtectedPath, "application/json")), HttpStatusCode.Unauthorized);
        }

        // #118 regression: a login form POST left over from the removed Razor pages (an old tab) used to be able to end
        // in an empty, type-less body, which Safari saved as a file named "Login". It must never reach the client empty.
        [Fact]
        public async Task Browser_form_post_to_a_removed_identity_page_redirects_to_the_spa_error_route()
        {
            using var client = NewClient();

            var res = await client.SendAsync(StaleLoginPost(BrowserAccept));

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal($"{AppFixture.SpaBase}/error?status=404", res.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task Fetch_post_to_a_removed_identity_page_gets_problem_json()
        {
            using var client = NewClient();

            await AssertProblem(await client.SendAsync(StaleLoginPost(FetchAccept)), HttpStatusCode.NotFound);
        }

        [Theory]
        [InlineData("/")]
        [InlineData("/Index")]
        [InlineData("/StatusCode?statusCode=404")]
        [InlineData("/Identity/Account/Login")]
        [InlineData("/Identity/Account/Register")]
        [InlineData("/Identity/Account/Manage")]
        [InlineData("/Identity/Account/StripeOnboarding")]
        [InlineData("/Identity/lib/jquery/dist/jquery.js")] // a Default UI static asset
        [InlineData("/lib/jquery/dist/jquery.js")]
        public async Task Removed_razor_routes_and_assets_are_gone(string path)
        {
            using var client = NewClient();

            await AssertProblem(await client.SendAsync(Request(HttpMethod.Get, path, FetchAccept)), HttpStatusCode.NotFound);
        }

        private static HttpRequestMessage StaleLoginPost(string accept)
        {
            var req = Request(HttpMethod.Post, "/Identity/Account/Login", accept);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Input.Email"] = "nobody@test.local",
                ["Input.Password"] = "x",
            });
            return req;
        }
    }
}
