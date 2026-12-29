using System.Net;
using MyHub.VideoHosting.API.Composition;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>Headers and host checks the real pipeline applies to every response.</summary>
    [Collection("app")]
    public class ResponseHardeningTests
    {
        private readonly AppFixture _app;
        public ResponseHardeningTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Html_pages_refuse_framing_also_from_the_output_cache()
        {
            for (var i = 0; i < 2; i++)
            {
                var res = await _app.Client.GetAsync("/pages/showcase");

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal(FrameProtectionExtensions.ContentSecurityPolicy, Assert.Single(res.Headers.GetValues("Content-Security-Policy")));
                Assert.Equal("DENY", Assert.Single(res.Headers.GetValues("X-Frame-Options")));
            }
        }

        [Fact]
        public async Task Json_responses_carry_no_framing_headers()
        {
            var res = await _app.Client.GetAsync("/Settings/public");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.False(res.Headers.Contains("Content-Security-Policy"));
            Assert.False(res.Headers.Contains("X-Frame-Options"));
        }

        [Theory]
        [InlineData("localhost", HttpStatusCode.OK)]
        [InlineData("test.myhub.local", HttpStatusCode.OK)]
        [InlineData("evil.example", HttpStatusCode.BadRequest)]
        public async Task Only_allowed_hosts_are_served(string host, HttpStatusCode expected)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/version");
            req.Headers.Host = host;

            Assert.Equal(expected, (await _app.Client.SendAsync(req)).StatusCode);
        }
    }
}
