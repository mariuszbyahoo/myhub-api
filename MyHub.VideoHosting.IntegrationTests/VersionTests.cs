using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // GET /version — anonymous deploy-verification endpoint (no auth), returns the commit + build info.
    [Collection("app")]
    public class VersionTests
    {
        private readonly AppFixture _app;
        public VersionTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Version_is_anonymous_200_with_commit_and_build_fields()
        {
            var res = await _app.Client.GetAsync("/version"); // no Authorization header
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Contains("commit", body);
            Assert.Contains("buildTime", body);
            Assert.Contains("version", body);
        }
    }
}
