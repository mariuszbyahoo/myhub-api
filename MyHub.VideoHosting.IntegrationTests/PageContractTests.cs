using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // The page engine's shared contract, server side: every fixture of DTOs/Contract goes through the admin API and
    // Postgres, is fetched as HTML, and must show the fixture's text and links. The client renders the same files.
    // Plus page theme, layout and the inquiry endpoints.
    [Collection("app")]
    public class PageContractTests
    {
        private readonly AppFixture _app;
        public PageContractTests(AppFixture app) => _app = app;

        private static readonly string Contract = Path.Combine(FindRoot(), "MyHub.VideoHosting.DTOs", "Contract");

        private static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MyHub.VideoHosting.sln"))) dir = dir.Parent;
            return dir!.FullName;
        }

        private static JsonObject Fixture(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(Contract, "fixtures", name + ".json")))!.AsObject();

        private Task<HttpResponseMessage> Admin(HttpMethod method, string path, string? body = null, HttpClient? client = null)
        {
            var r = new HttpRequestMessage(method, path);
            if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return (client ?? _app.Client).SendAsync(r);
        }

        private async Task Publish(string slug, string sections, string? meta = null)
        {
            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}");
            Assert.Equal(HttpStatusCode.Created, (await Admin(HttpMethod.Post, "/admin/pages", $$"""{"slug":"{{slug}}","title":"Title {{slug}}"}""")).StatusCode);
            var put = await Admin(HttpMethod.Put, $"/admin/pages/{slug}/draft", sections);
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            if (meta != null) Assert.Equal(HttpStatusCode.NoContent, (await Admin(HttpMethod.Patch, $"/admin/pages/{slug}/meta", meta)).StatusCode);
            Assert.True((await Admin(HttpMethod.Post, $"/admin/pages/{slug}/publish")).IsSuccessStatusCode);
        }

        private static string Main(string html) => Regex.Match(html, "<main>(.*)</main>", RegexOptions.Singleline).Groups[1].Value;

        // The same two functions exist in the client's contract.test.js.
        private static string VisibleText(string html) =>
            Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", " ")), @"\s+", " ").Trim();

        private static string[][] Links(string html) => Regex.Matches(html, "<a ([^>]*)>(.*?)</a>", RegexOptions.Singleline).Select(m =>
        {
            string Attribute(string name) => WebUtility.HtmlDecode(Regex.Match(m.Groups[1].Value, $"(?:^| ){name}=\"([^\"]*)\"").Groups[1].Value);
            var href = Attribute("href");
            if (href.StartsWith("https://spa.test.local/")) href = href["https://spa.test.local".Length..]; // absolute here, relative in the SPA
            return new[] { VisibleText(m.Groups[2].Value), href, Attribute("target") }.Where(x => x != "").ToArray();
        }).ToArray();

        public static TheoryData<string> Fixtures()
        {
            var data = new TheoryData<string>();
            foreach (var file in Directory.GetFiles(Path.Combine(Contract, "fixtures"), "*.json").Order()) data.Add(Path.GetFileNameWithoutExtension(file));
            return data;
        }

        [Theory]
        [MemberData(nameof(Fixtures))]
        public async Task A_fixture_is_rendered_with_its_text_and_links(string name)
        {
            var fixture = Fixture(name);
            var slug = "contract-" + name.ToLowerInvariant();
            await Publish(slug, $"[{fixture["section"]!.ToJsonString()}]");
            var main = Main(await _app.Client.GetStringAsync($"/pages/{slug}"));

            Assert.Equal((string)fixture["text"]!, VisibleText(main));
            Assert.Equal(fixture["links"]!.Deserialize<string[][]>(), Links(main));
            Assert.DoesNotContain("<script", main);
            if (fixture["section"]!["anchorId"] is { } anchor) Assert.Single(Regex.Matches(main, $" id=\"{anchor}\""));

            var doc = JsonNode.Parse(await _app.Client.GetStringAsync($"/pages/{slug}/doc"))!;
            Assert.Equal((string)fixture["section"]!["type"]!, (string)doc["sections"]![0]!["type"]!);
            await Admin(HttpMethod.Delete, $"/admin/pages/{slug}");
        }

        [Fact]
        public async Task The_save_refusal_names_the_section_and_the_field()
        {
            await Publish("refusal", "[]");
            var section = Fixture("courseOffer")["section"]!;
            section["lowestPrice30Days"] = null;
            var refused = await Admin(HttpMethod.Put, "/admin/pages/refusal/draft", $$"""[{"type":"faq"},{{section.ToJsonString()}}]""");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("Section 1 (courseOffer): lowestPrice30Days is required when regularPrice is set.", await refused.Content.ReadAsStringAsync());
            var unknown = await Admin(HttpMethod.Put, "/admin/pages/refusal/draft", """[{"type":"separator","style":"dots"}]""");
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            Assert.Contains("$[0].style", await unknown.Content.ReadAsStringAsync());
        }

        // ── Theme and layout ─────────────────────────────────────────────────────────────────────────────

        private static Dictionary<string, string> Variables(string html)
        {
            var style = WebUtility.HtmlDecode(Regex.Match(html, "<div class=\"mk-page[^\"]*\"(?: style=\"([^\"]*)\")?>").Groups[1].Value);
            return style.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Split(':', 2)).ToDictionary(d => d[0], d => d[1]);
        }

        [Fact]
        public async Task A_page_theme_becomes_variables_on_that_page_only()
        {
            await Publish("theme-none", """[{"type":"faq"}]""");
            var plain = await _app.Client.GetStringAsync("/pages/theme-none");
            Assert.Empty(Variables(plain));
            Assert.DoesNotContain("mk-themed\"", plain);

            await Publish("theme-own", """[{"type":"faq"}]""");
            foreach (var c in JsonNode.Parse(File.ReadAllText(Path.Combine(Contract, "theme-cases.json")))!.AsArray())
            {
                var expected = c!["variables"]!.Deserialize<Dictionary<string, string>>()!;
                var patch = await Admin(HttpMethod.Patch, "/admin/pages/theme-own/meta", $$"""{"title":"T","theme":{{c["theme"]!.ToJsonString()}}}""");
                Assert.Equal(expected.Count == 0 ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent, patch.StatusCode);
                if (expected.Count == 0) continue;
                var html = await _app.Client.GetStringAsync("/pages/theme-own");
                Assert.Equal(expected.OrderBy(v => v.Key), Variables(html).OrderBy(v => v.Key));
                // The header, the footer and <head> stay outside the element that carries the variables.
                Assert.DoesNotContain("style=\"--c-", html.Replace(Main(html), ""));
            }
            Assert.Equal(plain, await _app.Client.GetStringAsync("/pages/theme-none"));
            var doc = JsonNode.Parse(await _app.Client.GetStringAsync("/pages/theme-own/doc"))!;
            Assert.Equal("HighContrast", (string)doc["theme"]!["preset"]!);

            Assert.True((await Admin(HttpMethod.Patch, "/admin/pages/theme-own/meta", """{"title":"T","theme":{}}""")).IsSuccessStatusCode);
            Assert.Empty(Variables(await _app.Client.GetStringAsync("/pages/theme-own")));
        }

        [Fact]
        public async Task Landing_has_a_logo_header_and_the_footer()
        {
            await Publish("layout-it", """[{"type":"faq"}]""");
            var standard = await _app.Client.GetStringAsync("/pages/layout-it");
            Assert.Contains("class=\"mk-backnav\"", standard);
            Assert.DoesNotContain("<header class=\"mk-landing-head\"", standard);

            Assert.True((await Admin(HttpMethod.Patch, "/admin/pages/layout-it/meta", """{"title":"T","layout":"landing"}""")).IsSuccessStatusCode);
            var landing = await _app.Client.GetStringAsync("/pages/layout-it");
            Assert.Contains("<header class=\"mk-landing-head\"", landing);
            Assert.Contains("class=\"mk-page mk-landing\"", landing);
            Assert.DoesNotContain("class=\"mk-backnav\"", landing);
            Assert.Contains("<footer class=\"mk-footer\">", landing);
            Assert.Equal("landing", (string)JsonNode.Parse(await _app.Client.GetStringAsync("/pages/layout-it/doc"))!["layout"]!);
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin(HttpMethod.Patch, "/admin/pages/layout-it/meta", """{"title":"T","layout":"wide"}""")).StatusCode);
        }

        // ── Inquiries ────────────────────────────────────────────────────────────────────────────────────

        private static string Form(string slugMode = "inquiryForm") => $"[{Fixture(slugMode)["section"]!.ToJsonString()}]";

        private async Task<IReadOnlyList<DTOs.Pages.InquiryDto>> Stored(string slug)
        {
            using var scope = _app.NewScope();
            return (await scope.ServiceProvider.GetRequiredService<IPageInquiryRepository>().List(slug, null))!;
        }

        private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        [Fact]
        public async Task A_valid_inquiry_is_stored_and_mailed_to_the_owner()
        {
            const string slug = "inquiry-json";
            await Publish(slug, Form());
            var client = _app.CreateAccountApiClient(); // the same app and database, with its mail recorded
            var sent = await client.PostAsync($"/pages/{slug}/inquiries", Json("""
                {"sectionId":"signup","fullName":" Jan Nowak ","email":"jan@example.com","peopleCount":"8","audience":"Group","company":"switched off","message":"<b>Hi</b>","consent":"true","ip":"1.2.3.4"}
                """));
            Assert.Equal(HttpStatusCode.NoContent, sent.StatusCode);

            var row = Assert.Single(await Stored(slug));
            Assert.Equal("signup", row.SectionId);
            Assert.Equal(new Dictionary<string, string> { ["fullName"] = "Jan Nowak", ["email"] = "jan@example.com", ["peopleCount"] = "8", ["audience"] = "Group", ["message"] = "<b>Hi</b>" }, row.Values);

            var mail = Assert.Single(await _app.AccountApiEmails.WaitForAsync(m => m.Subject.Contains("Title " + slug)));
            Assert.Equal(AppFixture.AdminEmail, mail.To);
            Assert.Contains("E-mail: jan@example.com\n", mail.Message);

            var list = JsonNode.Parse(await (await Admin(HttpMethod.Get, $"/admin/pages/{slug}/inquiries")).Content.ReadAsStringAsync())!.AsArray();
            Assert.Equal("Jan Nowak", (string)list.Single()!["values"]!["fullName"]!);
            var csv = await Admin(HttpMethod.Get, $"/admin/pages/{slug}/inquiries.csv");
            Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
            Assert.Contains("\"Jan Nowak\"", await csv.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client.GetAsync($"/admin/pages/{slug}/inquiries")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Admin(HttpMethod.Get, "/admin/pages/no-such-page/inquiries")).StatusCode);
        }

        [Fact]
        public async Task Refused_inquiries_store_nothing()
        {
            const string slug = "inquiry-refused";
            await Publish(slug, Form());
            async Task<(HttpStatusCode, string)> Post(string body)
            {
                var r = await _app.Client.PostAsync($"/pages/{slug}/inquiries", Json(body));
                return (r.StatusCode, await r.Content.ReadAsStringAsync());
            }
            // The stored form decides, not the request.
            Assert.Equal((HttpStatusCode.BadRequest, """{"errors":{"fullName":"required","email":"email","audience":"option","consent":"consent"}}"""),
                await Post("""{"sectionId":"signup","email":"jan","audience":"Other"}"""));
            Assert.Equal(HttpStatusCode.NotFound, (await Post("""{"sectionId":"other","fullName":"a","email":"a@example.com","consent":"true"}""")).Item1);
            // Honeypot: the bot is told all is well.
            Assert.Equal(HttpStatusCode.NoContent, (await Post("""{"sectionId":"signup","fullName":"a","email":"a@example.com","consent":"true","website":"https://spam.example"}""")).Item1);
            Assert.Empty(await Stored(slug));
        }

        [Fact]
        public async Task An_external_form_takes_no_posts()
        {
            const string slug = "inquiry-external";
            await Publish(slug, Form("inquiryFormExternal").Replace("\"type\"", "\"anchorId\":\"signup\",\"type\""));
            var html = Main(await _app.Client.GetStringAsync($"/pages/{slug}"));
            Assert.DoesNotContain("<form", html);
            Assert.DoesNotContain("<input", html);
            var post = await _app.Client.PostAsync($"/pages/{slug}/inquiries", Json("""{"sectionId":"signup","fullName":"a","email":"a@example.com","consent":"true"}"""));
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
            Assert.Empty(await Stored(slug));
        }

        [Fact]
        public async Task The_server_rendered_form_works_without_scripts()
        {
            const string slug = "inquiry-html";
            await Publish(slug, Form());
            var html = await _app.Client.GetStringAsync($"/pages/{slug}");
            Assert.Contains($"method=\"post\" action=\"{AppFixture.ApiUrl}/pages/{slug}/inquiries#signup\"", html);
            foreach (var name in new[] { "sectionId", "fullName", "email", "peopleCount", "audience", "message", "consent", "website" }) Assert.Contains($"name=\"{name}\"", html);
            foreach (var off in new[] { "company", "phone", "location", "combineWith" }) Assert.DoesNotContain($"name=\"{off}\"", html);

            async Task<HttpResponseMessage> Post(params (string, string)[] fields) => await _app.Client.PostAsync($"/pages/{slug}/inquiries",
                new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))));

            var bad = await Post(("sectionId", "signup"), ("fullName", "Jan \"N\""), ("email", "jan"), ("consent", "true"));
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.True(bad.Headers.CacheControl!.NoStore);
            var again = await bad.Content.ReadAsStringAsync();
            Assert.Contains("Enter a valid email address.", again);
            Assert.Contains("value=\"Jan &quot;N&quot;\"", again);
            Assert.Empty(await Stored(slug));

            var ok = await Post(("sectionId", "signup"), ("fullName", "Jan"), ("email", "jan@example.com"), ("consent", "true"));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var thanks = Main(await ok.Content.ReadAsStringAsync());
            Assert.Contains("role=\"status\">Thanks<", thanks);
            Assert.DoesNotContain("<form", thanks);
            Assert.Single(await Stored(slug));
            Assert.Contains("<form", await _app.Client.GetStringAsync($"/pages/{slug}")); // the cached page is untouched
        }

        [Fact]
        public async Task Inquiries_are_limited_per_ip()
        {
            async Task<int> Post(string ip) => (await _app.Server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/pages/no-such-page/inquiries";
                c.Request.ContentType = "application/json";
                var body = "{}"u8.ToArray();
                c.Request.ContentLength = body.Length;
                c.Request.Body = new MemoryStream(body);
                c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            })).Response.StatusCode;

            var limit = _app.Services.GetRequiredService<RateLimitSettings>()[RateLimitingExtensions.PageInquiry].PermitLimit;
            for (var i = 0; i < limit; i++) Assert.Equal(404, await Post("203.0.113.90"));
            Assert.Equal(429, await Post("203.0.113.90"));
            Assert.Equal(404, await Post("203.0.113.91"));
        }

        [Fact]
        public async Task Deleting_a_page_deletes_its_inquiries()
        {
            const string slug = "inquiry-delete";
            await Publish(slug, Form());
            using (var scope = _app.NewScope())
                Assert.True(await scope.ServiceProvider.GetRequiredService<IPageInquiryRepository>().Add(slug, "signup", new Dictionary<string, string> { ["email"] = "a@example.com" }));
            Assert.True((await Admin(HttpMethod.Delete, $"/admin/pages/{slug}")).IsSuccessStatusCode);
            using var after = _app.NewScope();
            var db = after.ServiceProvider.GetRequiredService<DAL.Contexts.AppDbContext>();
            Assert.DoesNotContain(db.PageInquiries.ToList(), i => i.Payload.Contains("a@example.com") && !db.Pages.Any(p => p.Id == i.PageId));
        }
    }
}
