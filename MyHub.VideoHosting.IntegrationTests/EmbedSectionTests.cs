using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // Embed section through the real host + Postgres: the admin draft endpoint enforces the configured
    // allowlist (appsettings Pages:Embed), and the SSR renderer emits a sandboxed, titled, lazy iframe.
    [Collection("app")]
    public class EmbedSectionTests
    {
        private const string AllowedUrl = "https://mariuszbyahoo.github.io/orderbook-replay/";
        private readonly AppFixture _app;
        public EmbedSectionTests(AppFixture app) => _app = app;

        private Task<HttpResponseMessage> Admin(HttpMethod method, string path, string? body = null)
        {
            var r = new HttpRequestMessage(method, path);
            if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(r);
        }

        private static string Draft(string url) => JsonSerializer.Serialize(
            new List<Section> { new EmbedSection { Url = url, Title = "Order Book Replay", Height = 900 } }, SectionJson.Options);

        [Fact]
        public async Task SaveDraft_accepts_allowlisted_and_rejects_other_embed_urls()
        {
            const string slug = "embed-allowlist-it";
            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}");
            Assert.Equal(HttpStatusCode.Created,
                (await Admin(HttpMethod.Post, "/admin/pages", $"{{\"slug\":\"{slug}\",\"title\":\"T\"}}")).StatusCode);

            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", Draft(AllowedUrl))).StatusCode);

            var bad = await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", Draft("https://evil.example/x"));
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("embed", await bad.Content.ReadAsStringAsync());

            // the rejected save did not overwrite the stored draft
            var draft = await (await Admin(HttpMethod.Get, $"/admin/pages/{slug}/draft")).Content.ReadAsStringAsync();
            Assert.Contains(AllowedUrl, draft);
            Assert.DoesNotContain("evil.example", draft);
        }

        [Fact]
        public async Task Embed_renders_sandboxed_titled_lazy_iframe()
        {
            const string slug = "embed-render-it";
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var existing = await db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
                if (existing != null) { db.Pages.Remove(existing); await db.SaveChangesAsync(); }
                var now = DateTime.UtcNow;
                var doc = new List<Section> { new EmbedSection { Heading = "EmbedHeading", Url = AllowedUrl, Title = "Order Book Replay", Height = 5000 } };
                db.Pages.Add(new Page { Slug = slug, IsHome = false, Title = "E", PublishedDoc = doc, DraftDoc = doc, UpdatedAt = now, PublishedAt = now });
                await db.SaveChangesAsync();
            }
            var res = await _app.Client.GetAsync($"/pages/{slug}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("mk-embed", html);
            Assert.Contains("EmbedHeading", html);
            Assert.Contains($"src=\"{AllowedUrl}\"", html);
            Assert.Contains("title=\"Order Book Replay\"", html);
            Assert.Contains("sandbox=\"allow-scripts allow-same-origin\"", html);
            Assert.Contains("loading=\"lazy\"", html);
            Assert.Contains("height=\"2000\"", html); // clamped
        }
    }
}
