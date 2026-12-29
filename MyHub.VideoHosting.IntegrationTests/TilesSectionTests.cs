using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // Tiles section through the real host + Postgres: create -> draft -> publish over the admin API, then the
    // server-rendered page and the in-app document.
    [Collection("app")]
    public class TilesSectionTests
    {
        private readonly AppFixture _app;
        public TilesSectionTests(AppFixture app) => _app = app;

        private Task<HttpResponseMessage> Admin(HttpMethod method, string path, string? body = null)
        {
            var r = new HttpRequestMessage(method, path);
            if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(r);
        }

        private static string Draft(string url) =>
            $$"""[{"type":"tiles","heading":"TilesHeading","items":[{"title":"Priced","priceLabel":"997 PLN","ctaLabel":"See it","url":"{{url}}"},{"title":"Unpriced","priceLabel":"","ctaLabel":"See it","url":"https://example.com/b"}]}]""";

        [Fact]
        public async Task Tiles_are_validated_published_and_rendered()
        {
            const string slug = "tiles-it";
            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}");
            Assert.Equal(HttpStatusCode.Created,
                (await Admin(HttpMethod.Post, "/admin/pages", $"{{\"slug\":\"{slug}\",\"title\":\"T\"}}")).StatusCode);

            foreach (var bad in new[] { "javascript:alert(1)", "data:text/html,x" })
            {
                var refused = await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", Draft(bad));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("tiles", await refused.Content.ReadAsStringAsync());
            }

            Assert.Equal(HttpStatusCode.NoContent,
                (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", Draft("https://example.com/a"))).StatusCode);
            Assert.True((await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).IsSuccessStatusCode);

            var html = await _app.Client.GetStringAsync($"/pages/{slug}");
            Assert.Contains("TilesHeading", html);
            Assert.Contains("href=\"https://example.com/a\" rel=\"noopener noreferrer\" target=\"_blank\"", html);
            Assert.Contains("997 PLN", html);
            Assert.Equal(1, html.Split("class=\"mk-tile-price\"").Length - 1); // no line for the empty label

            Assert.Contains("\"type\":\"tiles\"", await _app.Client.GetStringAsync($"/pages/{slug}/doc"));
        }
    }
}
