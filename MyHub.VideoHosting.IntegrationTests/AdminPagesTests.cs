using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // HTTP-boundary coverage for the L3a Draft/Publish backend through the real host + real Postgres:
    // draft never leaks to the public GET, Publish busts BOTH caches (in-memory + OutputCache), the admin
    // preview renders the draft, CRUD works, the home invariant holds, and every admin endpoint is gated.
    [Collection("app")]
    public class AdminPagesTests
    {
        private readonly AppFixture _app;
        public AdminPagesTests(AppFixture app) => _app = app;

        private HttpRequestMessage Req(HttpMethod method, string path, string token, string? body = null)
        {
            var r = new HttpRequestMessage(method, path);
            if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return r;
        }

        private Task<HttpResponseMessage> Admin(HttpMethod method, string path, string? body = null) =>
            _app.Client.SendAsync(Req(method, path, _app.MintAdminToken(), body));

        // A one-section draft (a Hero with a distinctive heading) serialized with the SHARED options.
        private static string HeroDraft(string heading) =>
            JsonSerializer.Serialize(new List<Section> { new HeroSection { Heading = heading } }, SectionJson.Options);

        private async Task CreateAsync(string slug) =>
            Assert.Equal(HttpStatusCode.Created,
                (await Admin(HttpMethod.Post, "/admin/pages", $"{{\"slug\":\"{slug}\",\"title\":\"T\"}}")).StatusCode);

        // PATCH the page-type meta. renderMode is sent as the STRING enum name ("InAppCsr"/"MarketingSsr")
        // to exercise the string-accept path (the property carries a JsonStringEnumConverter so it accepts
        // the same string the API EMITS, as well as the integer the editor sends — the Phase-0 lesson).
        private async Task SetPageType(string slug, string renderMode, bool showInNav, int navOrder) =>
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta",
                $"{{\"title\":\"T\",\"renderMode\":\"{renderMode}\",\"showInNav\":{(showInNav ? "true" : "false")},\"navOrder\":{navOrder}}}")).StatusCode);

        private async Task<List<string>> NavSlugs()
        {
            var res = await _app.Client.GetAsync("/pages/nav");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.EnumerateArray().Select(e => e.GetProperty("slug").GetString()!).ToList();
        }

        [Fact]
        public async Task SaveDraft_does_not_leak_and_Publish_busts_the_output_cache()
        {
            const string slug = "l3-evict-it";
            await CreateAsync(slug);

            // Draft v1 -> Publish -> the public GET serves v1 (and OutputCache now holds that render).
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", HeroDraft("draftversionone"))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).StatusCode);

            var g1 = await _app.Client.GetAsync($"/pages/{slug}");
            Assert.Equal(HttpStatusCode.OK, g1.StatusCode);
            Assert.Contains("draftversionone", await g1.Content.ReadAsStringAsync());

            // Save a NEW draft but do NOT publish -> the public GET must still show v1 (draft doesn't leak,
            // and the cached render is unchanged).
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", HeroDraft("draftversiontwo"))).StatusCode);
            var g2body = await (await _app.Client.GetAsync($"/pages/{slug}")).Content.ReadAsStringAsync();
            Assert.Contains("draftversionone", g2body);
            Assert.DoesNotContain("draftversiontwo", g2body);

            // Publish -> in-memory cache invalidated AND OutputCache page:{slug} tag evicted -> re-GET is fresh.
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).StatusCode);
            var g3body = await (await _app.Client.GetAsync($"/pages/{slug}")).Content.ReadAsStringAsync();
            Assert.Contains("draftversiontwo", g3body); // fresh, not the stale cached v1
        }

        [Fact]
        public async Task Preview_renders_the_draft_of_an_unpublished_page()
        {
            const string slug = "l3-preview-it";
            await CreateAsync(slug);
            await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", HeroDraft("previewmeplease"));

            // The page is unpublished, so the PUBLIC route 404s...
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync($"/pages/{slug}")).StatusCode);
            // ...but the admin preview renders the DRAFT through the same SectionRenderer.
            var res = await Admin(HttpMethod.Get, $"/admin/pages/{slug}/preview");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("previewmeplease", html);
            Assert.Contains("mk-hero", html);
        }

        [Fact]
        public async Task Create_lists_unpublished_then_delete_removes_it_and_home_invariant_holds()
        {
            const string slug = "l3-crud-it";
            await CreateAsync(slug);

            // A brand-new page is unpublished -> the public route 404s.
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync($"/pages/{slug}")).StatusCode);
            // Duplicate create -> 409.
            Assert.Equal(HttpStatusCode.Conflict,
                (await Admin(HttpMethod.Post, "/admin/pages", $"{{\"slug\":\"{slug}\",\"title\":\"dup\"}}")).StatusCode);

            var listBody = await (await Admin(HttpMethod.Get, "/admin/pages")).Content.ReadAsStringAsync();
            using (var doc = JsonDocument.Parse(listBody))
            {
                var pages = doc.RootElement.EnumerateArray().ToList();
                Assert.Contains(pages, e => e.GetProperty("slug").GetString() == slug && !e.GetProperty("isPublished").GetBoolean());
                // Exactly one home page across the instance (the seeded showcase) — the filtered-unique holds.
                Assert.Single(pages.Where(e => e.GetProperty("isHome").GetBoolean()));
            }

            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Delete, $"/admin/pages/{slug}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync($"/pages/{slug}")).StatusCode);
        }

        [Fact]
        public async Task Meta_edit_persists_and_reflects_in_the_rendered_head()
        {
            const string slug = "l4-meta-it";
            await CreateAsync(slug);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", HeroDraft("metabody"))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).StatusCode);

            // Body also carries the page-types redesign fields (phase 0) to exercise the extended wire
            // contract; they're stored, not yet reflected in the rendered head. navCategory must be
            // lowercase — SlugRules rejects uppercase on purpose (see the "uppercase" 400 case below).
            var patch = await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta",
                "{\"title\":\"L4MetaTitle\",\"metaDescription\":\"L4MetaDescription\",\"ogImageKey\":\"https://cdn.test/og-l4.jpg\"," +
                "\"renderMode\":1,\"showInNav\":true,\"navOrder\":3,\"navCategory\":\"docs\"}");
            Assert.Equal(HttpStatusCode.NoContent, patch.StatusCode);

            // The public GET reflects it (meta is page-level; the PATCH evicted the caches).
            var html = await (await _app.Client.GetAsync($"/pages/{slug}")).Content.ReadAsStringAsync();
            Assert.Contains("<title>L4MetaTitle</title>", html);
            Assert.Contains("L4MetaDescription", html);
            Assert.Contains("https://cdn.test/og-l4.jpg", html);          // og:image now present
            Assert.Contains("name=\"twitter:card\" content=\"summary_large_image\"", html); // image -> large card
        }

        [Fact]
        public async Task Nav_lists_only_published_inapp_shown_pages_in_order_and_updates_on_publish()
        {
            const string A = "p3-nav-a", B = "p3-nav-b", C = "p3-nav-c", D = "p3-nav-d", E = "p3-nav-e";
            foreach (var s in new[] { A, B, C, D, E }) await CreateAsync(s);

            // A: InAppCsr + ShowInNav + published, navOrder 2.
            await SetPageType(A, "InAppCsr", true, 2);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{A}/publish")).StatusCode);
            // B: InAppCsr + ShowInNav + published, navOrder 1 -> must sort before A.
            await SetPageType(B, "InAppCsr", true, 1);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{B}/publish")).StatusCode);
            // C: InAppCsr + published but ShowInNav=false -> excluded.
            await SetPageType(C, "InAppCsr", false, 0);
            await Admin(HttpMethod.Post, $"/admin/pages/{C}/publish");
            // D: MarketingSsr + ShowInNav + published -> excluded (marketing pages are not in the app nav).
            await SetPageType(D, "MarketingSsr", true, 0);
            await Admin(HttpMethod.Post, $"/admin/pages/{D}/publish");
            // E: InAppCsr + ShowInNav but NOT published -> excluded until published below.
            await SetPageType(E, "InAppCsr", true, 0);

            var slugs = await NavSlugs();
            Assert.DoesNotContain(C, slugs);
            Assert.DoesNotContain(D, slugs);
            Assert.DoesNotContain(E, slugs);
            var iB = slugs.IndexOf(B);
            var iA = slugs.IndexOf(A);
            Assert.True(iA >= 0 && iB >= 0, "A and B must both appear in the nav");
            Assert.True(iB < iA, "B (navOrder 1) must sort before A (navOrder 2)");

            // Publishing E must refresh the nav ON PUBLISH (tag eviction), not on the 5-min TTL.
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{E}/publish")).StatusCode);
            Assert.Contains(E, await NavSlugs());

            foreach (var s in new[] { A, B, C, D, E }) await Admin(HttpMethod.Delete, $"/admin/pages/{s}");
        }

        [Fact]
        public async Task Doc_endpoint_returns_published_json_and_404s_when_unpublished()
        {
            const string slug = "p1-doc-it";

            // Unknown slug -> 404.
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync($"/pages/{slug}/doc")).StatusCode);

            // Created + drafted but NOT published -> 404 (draft never leaks through the JSON read-side).
            await CreateAsync(slug);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", HeroDraft("docjsonheading"))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync($"/pages/{slug}/doc")).StatusCode);

            // Published -> 200 application/json, with the STRING discriminator + STRING renderMode enum.
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).StatusCode);
            var res = await _app.Client.GetAsync($"/pages/{slug}/doc");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("application/json", res.Content.Headers.ContentType?.MediaType);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(slug, root.GetProperty("slug").GetString());
            // New pages default to InAppCsr, serialized as the STRING enum name (the Phase-0 lesson).
            Assert.Equal("InAppCsr", root.GetProperty("renderMode").GetString());
            var first = root.GetProperty("sections")[0];
            Assert.Equal("hero", first.GetProperty("type").GetString());          // string discriminator
            Assert.Equal("docjsonheading", first.GetProperty("heading").GetString());

            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}"); // cleanup
        }

        [Fact]
        public async Task Create_rejects_url_unsafe_slugs()
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Post, "/admin/pages", "{\"slug\":\"my page\",\"title\":\"T\"}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Post, "/admin/pages", "{\"slug\":\"Bad!\",\"title\":\"T\"}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Post, "/admin/pages", "{\"slug\":\"UPPER\",\"title\":\"T\"}")).StatusCode);
            // A valid slug still creates.
            const string ok = "slug-ok-it";
            await Admin(HttpMethod.Delete, $"/admin/pages/{ok}");
            Assert.Equal(HttpStatusCode.Created, (await Admin(HttpMethod.Post, "/admin/pages", $"{{\"slug\":\"{ok}\",\"title\":\"T\"}}")).StatusCode);
            await Admin(HttpMethod.Delete, $"/admin/pages/{ok}");
        }

        [Fact]
        public async Task Meta_rejects_url_unsafe_navCategory_but_allows_empty()
        {
            const string slug = "meta-cat-it";
            await CreateAsync(slug);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta", "{\"title\":\"T\",\"navCategory\":\"my cat\"}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta", "{\"title\":\"T\",\"navCategory\":\"Docs\"}")).StatusCode); // uppercase
            // null / empty / valid lowercase category are accepted.
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta", "{\"title\":\"T\",\"navCategory\":null}")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta", "{\"title\":\"T\",\"navCategory\":\"docs\"}")).StatusCode);
            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}");
        }

        [Fact]
        public async Task Every_admin_endpoint_is_admin_gated()
        {
            var sub = _app.MintToken("subscriber");
            // showcase is a real page, but authorization runs BEFORE the handler, so none of these execute.
            (HttpMethod method, string path)[] cases =
            {
                (HttpMethod.Get, "/admin/pages"),
                (HttpMethod.Post, "/admin/pages"),
                (HttpMethod.Get, "/admin/pages/showcase/draft"),
                (HttpMethod.Put, "/admin/pages/showcase/draft"),
                (HttpMethod.Post, "/admin/pages/showcase/publish"),
                (HttpMethod.Patch, "/admin/pages/showcase/meta"),
                (HttpMethod.Delete, "/admin/pages/showcase"),
                (HttpMethod.Get, "/admin/pages/showcase/preview"),
            };
            foreach (var (method, path) in cases)
            {
                var res = await _app.Client.SendAsync(Req(method, path, sub));
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }
        }
    }
}
