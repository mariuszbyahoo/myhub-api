using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-136 (B12a): the entry-notice overlay fragment — its markup contract with the client script
    // (KAN-130), the encoding rules (the security surface), language resolution, the anonymous
    // GET /entry-notice/fragment boundary, and the SSR marketing layout that embeds it.
    public class EntryNoticeFragmentTests
    {
        private const string ClientUrl = "https://myhub.example";

        private static LocalizedText Text(string en, string pl) => new() { ["en"] = en, ["pl"] = pl };

        private static MyHubSettingsModel Settings(Action<EntryNoticeModel>? configure = null)
        {
            var model = new MyHubSettingsModel { SupportedLanguages = new[] { "en", "pl" }, DefaultLanguage = "en" };
            var notice = model.EntryNotice;
            notice.Enabled = true;
            notice.Title = Text("Before you enter", "Zanim wejdziesz");
            notice.Body = Text("First paragraph.", "Pierwszy akapit.");
            notice.AcknowledgeLabel = Text("Enter", "Wejdź");
            notice.Version = 3;
            configure?.Invoke(notice);
            return model;
        }

        private static string Build(EntryNoticeModel notice, string language = "en")
            => EntryNoticeRenderer.BuildFragment(notice, language, "en", ClientUrl);

        // ── the markup contract ──────────────────────────────────────────────────────

        [Fact]
        public void The_fragment_matches_the_contract_shape_exactly()
        {
            var notice = Settings(n =>
            {
                n.Body = Text("One.\n\nTwo.", "Jeden.\n\nDwa.");
                n.DeclineLabel = Text("Leave", "Wyjdź");
                n.DeclineRedirectUrl = "/goodbye";
            }).EntryNotice;

            var expected =
                "<div id=\"entry-notice\" role=\"dialog\" aria-modal=\"true\" aria-labelledby=\"entry-notice-title\" data-version=\"3\" data-decline-url=\"/goodbye\">\n" +
                "<style>" + EntryNoticeRenderer.Style + "</style>\n" +
                "<div class=\"entry-notice__panel\">\n" +
                "<h1 id=\"entry-notice-title\">Before you enter</h1>\n" +
                "<p>One.</p>\n" +
                "<p>Two.</p>\n" +
                "<button type=\"button\" data-entry-notice=\"ack\">Enter</button>\n" +
                "<button type=\"button\" data-entry-notice=\"decline\">Leave</button>\n" +
                "</div>\n" +
                "</div>\n" +
                "<script src=\"https://myhub.example/entry-notice.js\" defer></script>\n";

            Assert.Equal(expected, Build(notice));
        }

        [Fact]
        public void No_decline_label_means_no_decline_button_and_an_empty_decline_url()
        {
            var html = Build(Settings().EntryNotice);

            Assert.DoesNotContain("data-entry-notice=\"decline\"", html);
            Assert.Contains("data-decline-url=\"\"", html);
        }

        [Fact]
        public void The_style_is_a_constant_that_works_with_no_other_css()
        {
            var style = EntryNoticeRenderer.Style;

            Assert.Contains("position:fixed", style);
            Assert.Contains("inset:0", style);
            Assert.Contains("z-index:2147483647", style);
            Assert.Contains("background:var(--c-surface-0,#0a1622)", style);
            Assert.Contains("html{overflow:hidden}", style);
            // Every literal colour is a var() fallback — no bare hex anywhere.
            Assert.DoesNotMatch(new Regex(@"(?<!,)#[0-9a-fA-F]{3,6}\b"), style.Replace("#entry-notice", string.Empty));

            // KAN-142: every token the overlay reads must be one an instance can override; a non-canonical
            // name (the old --c-bg) silently ignores branding.
            var tokens = Regex.Matches(style, @"var\((--[a-zA-Z0-9-]+)").Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.NotEmpty(tokens);
            Assert.All(tokens, t => Assert.Contains(t, BrandingPolicy.CanonicalTokens));
            // ...and every var() carries a hard fallback, because the SPA CSS is not loaded at first paint.
            Assert.DoesNotMatch(new Regex(@"var\(--[a-zA-Z0-9-]+\)"), style);
        }

        // ── rendering rules: the security surface ────────────────────────────────────

        [Fact]
        public void A_body_carrying_a_script_tag_renders_as_visible_escaped_text()
        {
            // Hand-edited into the jsonb past B11's write-path validation.
            var html = Build(Settings(n => n.Body = LocalizedText.For("en", "<script>alert(1)</script>")).EntryNotice);

            Assert.DoesNotContain("<script>alert", html);
            Assert.Contains("<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>", html);
            // The only <script> element is the client script tag.
            Assert.Single(Regex.Matches(html, "<script"));
        }

        [Fact]
        public void Every_admin_string_is_html_encoded()
        {
            var html = Build(Settings(n =>
            {
                n.Title = LocalizedText.For("en", "<b>\"Title\"</b>");
                n.AcknowledgeLabel = LocalizedText.For("en", "<img src=x onerror=alert(1)>");
                n.DeclineLabel = LocalizedText.For("en", "Leave & go");
            }).EntryNotice);

            Assert.Contains("<h1 id=\"entry-notice-title\">&lt;b&gt;&quot;Title&quot;&lt;/b&gt;</h1>", html);
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;</button>", html);
            Assert.Contains(">Leave &amp; go</button>", html);
            Assert.DoesNotContain("<img", html);
            Assert.DoesNotContain("<b>", html);
        }

        [Fact]
        public void Polish_text_stays_readable_rather_than_entity_encoded()
        {
            var html = Build(Settings().EntryNotice, "pl");

            Assert.Contains(">Zanim wejdziesz</h1>", html);
            Assert.Contains(">Wejdź</button>", html);
        }

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("//attacker.example/")]
        [InlineData("http://insecure.example/")]
        [InlineData("/x\" onclick=\"alert(1)")]
        public void An_unsafe_decline_url_is_emitted_empty(string url)
        {
            var html = Build(Settings(n => n.DeclineRedirectUrl = url).EntryNotice);

            Assert.Contains("data-decline-url=\"\"", html);
            Assert.DoesNotContain("attacker", html);
            Assert.DoesNotContain("javascript", html);
        }

        [Fact]
        public void A_safe_absolute_decline_url_is_attribute_encoded()
        {
            var html = Build(Settings(n => n.DeclineRedirectUrl = "https://example.com/a?b=1&c=2").EntryNotice);

            Assert.Contains("data-decline-url=\"https://example.com/a?b=1&amp;c=2\"", html);
        }

        [Fact]
        public void Blank_lines_split_paragraphs_and_single_line_breaks_become_br()
        {
            var html = Build(Settings(n => n.Body = LocalizedText.For("en",
                "Line one\nline two\r\n\r\nSecond paragraph\n   \nThird")).EntryNotice);

            Assert.Contains("<p>Line one<br>line two</p>\n<p>Second paragraph</p>\n<p>Third</p>\n", html);
        }

        // ── per-field fallback ───────────────────────────────────────────────────────

        [Fact]
        public void A_missing_translation_falls_back_per_field_to_the_default_language()
        {
            var html = Build(Settings(n =>
            {
                n.Title = LocalizedText.For("en", "English title");
                n.AcknowledgeLabel = Text("Enter", "Wejdź");
            }).EntryNotice, "pl");

            Assert.Contains(">English title</h1>", html);
            Assert.Contains(">Wejdź</button>", html);
        }

        [Fact]
        public void A_title_with_no_text_in_any_language_is_never_rendered_empty()
        {
            var html = Build(Settings(n =>
            {
                n.Title = new LocalizedText();
                n.AcknowledgeLabel = new LocalizedText();
            }).EntryNotice);

            Assert.Contains("<h1 id=\"entry-notice-title\">Notice</h1>", html);
            Assert.Contains("data-entry-notice=\"ack\">Continue</button>", html);
        }

        // ── acknowledgement cookie ───────────────────────────────────────────────────

        [Theory]
        [InlineData("3", true)]
        [InlineData("2", false)]
        [InlineData("4", false)]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("abc", false)]
        [InlineData(" 3", false)]
        [InlineData("-3", false)]
        public void Only_a_cookie_holding_exactly_the_current_version_counts_as_acknowledged(string? cookie, bool expected)
            => Assert.Equal(expected, EntryNoticeRenderer.IsAcknowledged(cookie, 3));

        // ── language resolution order ────────────────────────────────────────────────

        [Theory]
        [InlineData("pl", "en-US,en;q=0.9", "pl")]       // ?lang wins when supported
        [InlineData("PL", null, "pl")]                   // ...case-insensitively
        [InlineData("de", "pl-PL,pl;q=0.9", "pl")]       // unsupported ?lang -> Accept-Language
        [InlineData(null, "de-DE,pl;q=0.8,en;q=0.5", "pl")] // first SUPPORTED by quality
        [InlineData(null, "en;q=0.3,pl;q=0.9", "pl")]    // quality, not header order
        [InlineData(null, "pl;q=0,en;q=0.1", "en")]      // q=0 means "not this one"
        [InlineData(null, "de,fr", "en")]                // nothing supported -> DefaultLanguage
        [InlineData(null, null, "en")]                   // nothing at all -> DefaultLanguage
        [InlineData("xx", "garbage;;", "en")]            // junk everywhere -> DefaultLanguage
        public void Language_resolves_query_then_accept_language_then_default(string? query, string? acceptLanguage, string expected)
            => Assert.Equal(expected, EntryNoticeRenderer.ResolveLanguage(Settings(), query, acceptLanguage));

        [Fact]
        public void The_fallback_is_the_configured_default_language()
        {
            var settings = Settings();
            settings.DefaultLanguage = "pl";

            Assert.Equal("pl", EntryNoticeRenderer.ResolveLanguage(settings, null, "de"));
        }

        // ── server output-cache key ──────────────────────────────────────────────────

        [Fact]
        public void The_cache_key_varies_on_exactly_what_the_overlay_varies_on()
        {
            string Key(MyHubSettingsModel settings, string? cookie = null, string? acceptLanguage = null)
            {
                var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                if (cookie != null) ctx.Request.Headers.Cookie = cookie;
                if (acceptLanguage != null) ctx.Request.Headers.AcceptLanguage = acceptLanguage;
                var config = new ConfigurationBuilder().Build();
                return new EntryNoticeRenderer(new StubSettings(settings), config).CacheVaryKey(ctx.Request);
            }

            // Off: one constant key regardless of cookie or language, so the cache behaves as before.
            var off = Settings(n => n.Enabled = false);
            Assert.Equal(Key(off), Key(off, "entry_notice_ack=9", "pl"));

            var on = Settings();
            Assert.NotEqual(Key(on), Key(on, "entry_notice_ack=3"));          // acknowledged vs not
            Assert.NotEqual(Key(on, acceptLanguage: "en"), Key(on, acceptLanguage: "pl")); // language
            Assert.Equal(Key(on, "entry_notice_ack=3", "en"), Key(on, "entry_notice_ack=3", "pl")); // ack: no overlay at all
            Assert.Equal(Key(on), Key(on, "entry_notice_ack=2"));             // stale ack == no ack
            Assert.NotEqual(Key(on), Key(off));
        }

        // ── naming rule ──────────────────────────────────────────────────────────────

        [Fact]
        public void No_identifier_route_class_or_cookie_says_age()
        {
            var html = Build(Settings(n => n.DeclineLabel = LocalizedText.For("en", "Leave")).EntryNotice);
            var names = new[] { EntryNoticeRenderer.AckCookieName, "/entry-notice/fragment", nameof(EntryNoticeRenderer),
                nameof(EntryNoticeController), nameof(IEntryNoticeRenderer) };

            Assert.All(names, n => Assert.DoesNotMatch(new Regex(@"(^|[^a-z])age([^a-z]|$)", RegexOptions.IgnoreCase), n));
            // Every id/class/data-* in the markup is entry-notice*.
            foreach (Match m in Regex.Matches(html, "(?:id|class|data-entry-notice)=\"([^\"]*)\""))
                Assert.DoesNotMatch(new Regex(@"\bage\b", RegexOptions.IgnoreCase), m.Groups[1].Value);
        }

        // ── GET /entry-notice/fragment ───────────────────────────────────────────────

        [Fact]
        public async Task Enabled_and_no_cookie_returns_the_fragment_with_private_no_store_headers()
        {
            var settings = Settings();
            using var host = new Host(settings);

            var res = await host.Get("/entry-notice/fragment");
            var body = await res.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("text/html; charset=utf-8", res.Content.Headers.ContentType!.ToString());
            Assert.Equal("private, no-store", RawCacheControl(res));
            Assert.Equal("Cookie", Assert.Single(res.Headers.Vary));
            Assert.Equal(EntryNoticeRenderer.BuildFragment(settings.EntryNotice, "en", "en", ClientUrl), body);
        }

        [Fact]
        public async Task Disabled_returns_an_empty_body_with_the_same_headers()
        {
            using var host = new Host(Settings(n => n.Enabled = false));

            var res = await host.Get("/entry-notice/fragment");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(string.Empty, await res.Content.ReadAsStringAsync());
            Assert.Equal("private, no-store", RawCacheControl(res));
            Assert.Equal("Cookie", Assert.Single(res.Headers.Vary));
        }

        [Fact]
        public async Task A_cookie_equal_to_the_version_returns_an_empty_body()
        {
            using var host = new Host(Settings());

            var res = await host.Get("/entry-notice/fragment", cookie: "entry_notice_ack=3");

            Assert.Equal(string.Empty, await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task A_cookie_for_an_older_version_returns_the_fragment()
        {
            using var host = new Host(Settings());

            var res = await host.Get("/entry-notice/fragment", cookie: "entry_notice_ack=2");

            Assert.StartsWith("<div id=\"entry-notice\"", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task The_fragment_honours_lang_then_accept_language()
        {
            using var host = new Host(Settings());

            var byQuery = await (await host.Get("/entry-notice/fragment?lang=pl", acceptLanguage: "en")).Content.ReadAsStringAsync();
            var byHeader = await (await host.Get("/entry-notice/fragment", acceptLanguage: "pl-PL,pl;q=0.9")).Content.ReadAsStringAsync();
            var byDefault = await (await host.Get("/entry-notice/fragment?lang=de", acceptLanguage: "de")).Content.ReadAsStringAsync();

            Assert.Contains(">Zanim wejdziesz</h1>", byQuery);
            Assert.Contains(">Zanim wejdziesz</h1>", byHeader);
            Assert.Contains(">Before you enter</h1>", byDefault);
        }

        // ── the SSR marketing layout ─────────────────────────────────────────────────

        [Fact]
        public async Task An_ssr_page_with_the_notice_on_carries_it_as_the_first_child_of_body_and_keeps_the_content()
        {
            using var host = new Host(Settings());

            var res = await host.Get("/pages/showcase");
            var html = await res.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("private, no-store", RawCacheControl(res));
            Assert.Matches(new Regex(@"<body>\s*<div id=""entry-notice"""), html);
            var notice = html.IndexOf("<div id=\"entry-notice\"", StringComparison.Ordinal);
            var content = html.IndexOf("Showcase hero", StringComparison.Ordinal);
            Assert.True(content > notice, "the page content must follow the overlay");
            Assert.Contains("<main>", html);
        }

        [Fact]
        public async Task An_ssr_page_for_a_visitor_who_acknowledged_has_no_overlay_and_is_still_private()
        {
            using var host = new Host(Settings());

            var res = await host.Get("/pages/showcase", cookie: "entry_notice_ack=3");
            var html = await res.Content.ReadAsStringAsync();

            Assert.DoesNotContain("entry-notice", html);
            Assert.Contains("Showcase hero", html);
            Assert.Equal("private, no-store", RawCacheControl(res));
        }

        [Fact]
        public async Task With_the_notice_off_the_ssr_page_is_byte_identical_to_rendering_without_it()
        {
            using var host = new Host(Settings(n => n.Enabled = false));

            var res = await host.Get("/pages/showcase", cookie: "entry_notice_ack=1");
            var html = await res.Content.ReadAsStringAsync();
            // The pre-KAN-136 call: the renderer with no notice argument at all.
            var baseline = await host.RenderWithoutNotice();

            Assert.Equal(baseline, html);
            Assert.Equal("public, max-age=300, s-maxage=300", RawCacheControl(res));
            Assert.Empty(res.Headers.Vary);
        }

        // ── host plumbing ────────────────────────────────────────────────────────────

        // The header exactly as the server wrote it (HttpClient's typed CacheControl re-orders directives).
        private static string RawCacheControl(HttpResponseMessage res)
            => string.Join(", ", res.Headers.NonValidated["Cache-Control"]);

        private sealed class Host : IDisposable
        {
            private readonly TestServer _server;
            private readonly HttpClient _client;

            public Host(MyHubSettingsModel settings)
            {
                var builder = new WebHostBuilder()
                    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ClientUrl"] = ClientUrl + "/, https://other.example"
                    }))
                    .ConfigureServices(services =>
                    {
                        services.AddControllersWithViews().AddApplicationPart(typeof(PagesController).Assembly);
                        services.AddSingleton<ISettingsService>(new StubSettings(settings));
                        services.AddSingleton<IPageService>(new StubPages());
                        services.AddScoped<ISectionRenderer, SectionRenderer>();
                        services.AddScoped<IEntryNoticeRenderer, EntryNoticeRenderer>();
                        services.AddSingleton<MyHub.VideoHosting.API.Marketing.ICtaLinkResolver>(sp =>
                            new MyHub.VideoHosting.API.Marketing.CtaLinkResolver(
                                sp.GetRequiredService<MyHub.VideoHosting.API.Auth.IAccountLinkBuilder>(), ClientUrl, PaymentMode.None));
                        // RR-API-22: SectionRenderer takes the account links.
                        services.AddSingleton<MyHub.VideoHosting.API.Auth.IAccountLinkBuilder>(
                            new MyHub.VideoHosting.API.Auth.AccountLinkBuilder(
                                new MyHub.VideoHosting.API.Auth.AuthOptions { SpaBaseUrl = ClientUrl }));
                        services.AddLogging();
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(e => e.MapControllers());
                    });
                _server = new TestServer(builder);
                _client = _server.CreateClient();
            }

            public Task<HttpResponseMessage> Get(string route, string? cookie = null, string? acceptLanguage = null)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (cookie != null) request.Headers.Add("Cookie", cookie);
                if (acceptLanguage != null) request.Headers.Add("Accept-Language", acceptLanguage);
                return _client.SendAsync(request);
            }

            public async Task<string> RenderWithoutNotice()
            {
                using var scope = _server.Services.CreateScope();
                var renderer = scope.ServiceProvider.GetRequiredService<ISectionRenderer>();
                return await renderer.RenderPageAsync((await new StubPages().GetPublishedBySlug("showcase"))!);
            }

            public void Dispose()
            {
                _client.Dispose();
                _server.Dispose();
            }
        }

        private sealed class StubSettings : ISettingsService
        {
            private readonly MyHubSettingsModel _model;
            public StubSettings(MyHubSettingsModel model) => _model = model;
            public MyHubSettingsModel Get() => _model;
            public Task Update(MyHubSettingsModel model) => throw new NotSupportedException();
        }

        private sealed class StubPages : IPageService
        {
            public Task<PublishedPage?> GetPublishedBySlug(string slug) => Task.FromResult<PublishedPage?>(
                slug == "showcase"
                    ? new PublishedPage
                    {
                        Slug = "showcase",
                        Title = "Showcase",
                        Sections = new List<Section> { new HeroSection { Heading = "Showcase hero" } }
                    }
                    : null);

            public Task<PublishedPage?> GetHome() => GetPublishedBySlug("showcase");
            public void Invalidate(string slug) { }
            public Task<IReadOnlyList<PageNavItem>> GetNav() => throw new NotSupportedException();
            public Task<IReadOnlyList<PageSummary>> ListPages() => throw new NotSupportedException();
            public Task<PageMutationOutcome> CreatePage(string slug, string title) => throw new NotSupportedException();
            public Task<PublishedPage?> GetDraft(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> SaveDraft(string slug, IReadOnlyList<Section> sections) => throw new NotSupportedException();
            public Task<PageMutationOutcome> Publish(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> DeletePage(string slug) => throw new NotSupportedException();
            public Task<PageMutationOutcome> UpdateMeta(string slug, UpdatePageMetaRequest request) => throw new NotSupportedException();
        }
    }
}
