using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-113 (branding T1): the branding slice of the settings model, its write-path validation and its
    // anonymous projection.
    //
    // Same split as WebAnalyticsSettingsTests: pure policy rules first (fast, no host), then the REAL HTTP
    // boundary — the KAN-43 bug class (ordinal on the wire, name in the SPA) lives entirely in the
    // serializer and nothing below HTTP can observe it.
    //
    // The validation group is a SECURITY boundary, not form hygiene: token values are written into the DOM
    // as CSS custom properties, and asset URLs load for every anonymous visitor.
    public class BrandingSettingsTests
    {
        private const string CdnBase = "https://cdn.example.com";
        private const string OwnAsset = "https://cdn.example.com/branding/logo.png";

        private static MyHubSettingsModel WithTokens(params (string name, string value)[] tokens)
        {
            var model = new MyHubSettingsModel();
            foreach (var (name, value) in tokens) model.Branding.TokenOverrides[name] = value;
            return model;
        }

        private static MyHubSettingsModel WithLogo(string? url)
        {
            var model = new MyHubSettingsModel();
            model.Branding.LogoUrl = url;
            return model;
        }

        // ── defaults: a fresh instance looks exactly like today ──────────────────────

        [Fact]
        public void A_fresh_model_carries_todays_appearance()
        {
            var branding = new MyHubSettingsModel().Branding;

            Assert.Equal("MyHub", branding.ThemePreset);
            Assert.Empty(branding.TokenOverrides);
            Assert.Null(branding.StringOverrides);
            Assert.Null(branding.SiteName);
            Assert.Null(branding.LogoUrl);
            Assert.Null(branding.FaviconUrl);
            Assert.Null(branding.OgImageUrl);
            Assert.Null(branding.HeroImageUrl);
            Assert.Equal(NavVariant.Sidebar, branding.Layout.Nav);
            Assert.Equal(LibraryVariant.Grid, branding.Layout.Library);
            Assert.Equal(HeroVariant.Full, branding.Layout.Hero);
            Assert.Equal(Density.Comfortable, branding.Layout.Density);
        }

        [Fact]
        public void The_default_model_round_trips_through_storage_unchanged()
        {
            var json = JsonSerializer.Serialize(new MyHubSettingsModel(), SettingsJson.Options);
            var back = JsonSerializer.Deserialize<MyHubSettingsModel>(json, SettingsJson.Options)!;

            Assert.Equal(json, JsonSerializer.Serialize(back, SettingsJson.Options));
            Assert.Equal("MyHub", back.Branding.ThemePreset);
            Assert.Equal(NavVariant.Sidebar, back.Branding.Layout.Nav);
        }

        [Fact]
        public void A_stored_blob_from_before_branding_reads_as_the_default_branding()
        {
            // Every live instance's row predates this slice. It must read as today's appearance, not null.
            var legacy = """{"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"None","coolingOffDays":14}""";

            var model = JsonSerializer.Deserialize<MyHubSettingsModel>(legacy, SettingsJson.Options)!;

            Assert.NotNull(model.Branding);
            Assert.Equal("MyHub", model.Branding.ThemePreset);
            Assert.Empty(model.Branding.TokenOverrides);
            Assert.Equal(HeroVariant.Full, model.Branding.Layout.Hero);
            Assert.Null(BrandingPolicy.Validate(model, CdnBase));
        }

        [Fact]
        public void The_default_slice_is_valid_even_with_no_CDN_configured()
        {
            Assert.Null(BrandingPolicy.Validate(new MyHubSettingsModel(), null));
        }

        // ── rule: token NAMES are whitelisted ────────────────────────────────────────

        [Theory]
        [InlineData("--c-accent")]      // plausible-looking but not in the canonical set
        [InlineData("--C-GOLD")]        // custom property names are case-sensitive
        [InlineData("--mh-hover-t")]    // a real custom property, but not a -c* token
        [InlineData("color")]           // a plain CSS property
        [InlineData("")]
        public void An_unknown_token_name_reports_branding_unknown_token(string name)
        {
            Assert.Equal("branding-unknown-token",
                BrandingPolicy.Validate(WithTokens((name, "#7c3aed")), CdnBase));
        }

        [Fact]
        public void Every_canonical_token_is_accepted()
        {
            foreach (var name in BrandingPolicy.CanonicalTokens)
                Assert.Null(BrandingPolicy.Validate(
                    WithTokens((name, BrandingPolicy.IsFontToken(name) ? "Inter, sans-serif" : "#7c3aed")), CdnBase));
        }

        // ── font tokens: a font stack and nothing else ───────────────────────────────

        [Theory]
        [InlineData("Sancreek, Oswald, serif")]
        [InlineData("\"Source Sans 3\", Arial, sans-serif")]
        [InlineData("'Source Sans 3', sans-serif")]
        public void A_font_token_accepts_a_font_stack(string value)
        {
            Assert.Null(BrandingPolicy.Validate(WithTokens(("--font-display", value), ("--font-body", value)), CdnBase));
        }

        [Theory]
        [InlineData("url(https://attacker.example/x.woff2)")]
        [InlineData("URL(https://attacker.example/x.woff2)")]
        [InlineData("uRl(/brand/fonts/x.woff2)")]
        [InlineData("Inter, UrL(x)")]
        [InlineData("#7c3aed")]
        [InlineData("12px")]
        [InlineData("rgb(1,2,3)")]
        [InlineData("Inter;")]
        [InlineData("\"Inter")]
        [InlineData("")]
        public void A_font_token_refuses_everything_else(string value)
        {
            foreach (var name in new[] { "--font-display", "--font-body" })
            {
                Assert.Equal("branding-token-invalid", BrandingPolicy.Validate(WithTokens((name, value)), CdnBase));
                var stored = new BrandingModel { TokenOverrides = new Dictionary<string, string> { [name] = value } };
                Assert.Empty(BrandingPolicy.ForPublic(stored, CdnBase).TokenOverrides);
            }
        }

        // ── the SPA start language ───────────────────────────────────────────────────

        [Theory]
        [InlineData(null, null, null)]
        [InlineData("", null, null)]
        [InlineData("pl", null, "pl")]
        [InlineData("PL", "branding-default-language-invalid", null)]
        [InlineData("pl-PL", "branding-default-language-invalid", null)]
        [InlineData("<b>", "branding-default-language-invalid", null)]
        public void The_start_language_is_an_iso_code_or_absent(string? value, string? error, string? projected)
        {
            var model = new MyHubSettingsModel();
            model.Branding.DefaultLanguage = value;
            Assert.Equal(error, BrandingPolicy.Validate(model, CdnBase));
            Assert.Equal(projected, BrandingPolicy.ForPublic(model.Branding, CdnBase).DefaultLanguage);
        }

        // ── footer call to action ────────────────────────────────────────────────────

        [Theory]
        [InlineData("Zbudowane na MyHub", "https://myhub.com.pl", true)]
        [InlineData("x", "http://example.com/a?b=c", true)]
        [InlineData("", "https://example.com", false)]
        [InlineData("   ", "https://example.com", false)]
        [InlineData("x", "javascript:alert(1)", false)]
        [InlineData("x", "JaVaScRiPt:alert(1)", false)]
        [InlineData("x", "data:text/html,x", false)]
        [InlineData("x", "//evil.example", false)]
        [InlineData("x", "", false)]
        public void A_footer_cta_needs_a_text_and_an_http_url(string text, string url, bool valid)
        {
            var model = new MyHubSettingsModel();
            model.Branding.Footer = new FooterModel { Cta = new FooterCta { Text = text, Url = url } };

            Assert.Equal(valid ? null : BrandingPolicy.FooterCtaInvalidCode, BrandingPolicy.Validate(model, CdnBase));
            var projected = BrandingPolicy.ForPublic(model.Branding, CdnBase).Footer;
            Assert.NotNull(projected); // an invalid CTA is dropped; it never brings the default one back
            Assert.Equal(valid ? url : null, projected!.Cta?.Url);
        }

        [Fact]
        public void A_footer_cta_text_is_limited()
        {
            var model = new MyHubSettingsModel();
            model.Branding.Footer = new FooterModel
            {
                Cta = new FooterCta { Text = new string('x', BrandingPolicy.MaxFooterCtaTextLength + 1), Url = "https://example.com" }
            };
            Assert.Equal(BrandingPolicy.FooterCtaInvalidCode, BrandingPolicy.Validate(model, CdnBase));
        }

        [Theory]
        [InlineData("{}", false, false)]                        // never set: the default footer
        [InlineData("{\"footer\":null}", false, false)]
        [InlineData("{\"footer\":{\"cta\":null}}", true, false)] // set to nothing: no CTA
        [InlineData("{\"footer\":{\"cta\":{\"text\":\"x\",\"url\":\"https://example.com\"}}}", true, true)]
        public void The_footer_survives_storage_with_its_three_states(string json, bool footer, bool cta)
        {
            var model = System.Text.Json.JsonSerializer.Deserialize<BrandingModel>(json, SettingsJson.Options)!;
            var back = System.Text.Json.JsonSerializer.Deserialize<BrandingModel>(
                System.Text.Json.JsonSerializer.Serialize(model, SettingsJson.Options), SettingsJson.Options)!;
            Assert.Equal(footer, back.Footer != null);
            Assert.Equal(cta, back.Footer?.Cta != null);
            Assert.Null(BrandingPolicy.Validate(new MyHubSettingsModel { Branding = back }, CdnBase));
        }

        // ── rule: url( is refused in EVERY casing ────────────────────────────────────

        [Theory]
        [InlineData("url(https://attacker.example/x)")]
        [InlineData("urL(https://attacker.example/x)")]
        [InlineData("uRl(https://attacker.example/x)")]
        [InlineData("uRL(https://attacker.example/x)")]
        [InlineData("Url(https://attacker.example/x)")]
        [InlineData("UrL(https://attacker.example/x)")]
        [InlineData("URl(https://attacker.example/x)")]
        [InlineData("URL(https://attacker.example/x)")]
        [InlineData("#fff url(https://a.example)")]   // trailing a legitimate value
        [InlineData("url(#x)")]                        // even a same-document reference
        public void A_url_function_is_refused_in_any_casing(string value)
        {
            // The single most important rule of this ticket: a custom property carrying url(...) becomes a
            // live exfiltration channel the moment any rule uses it in background-image.
            Assert.False(BrandingPolicy.IsValidTokenValue(value));
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-gold", value)), CdnBase));
        }

        [Fact]
        public void A_backslash_escape_cannot_spell_url_without_the_letters()
        {
            // CSS escapes: "\75 rl(" is url( to the CSS parser. Backslashes are refused outright.
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-gold", @"\75 rl(x)")), CdnBase));
        }

        // ── rule: declaration/block/tag breakers and control characters ──────────────

        [Theory]
        [InlineData("#fff;")]
        [InlineData("#fff; background: red")]
        [InlineData("#fff}")]
        [InlineData("{#fff")]
        [InlineData("#fff<")]
        [InlineData("</style>")]
        [InlineData("Inter>")]
        public void Declaration_block_and_tag_characters_report_branding_token_invalid(string value)
        {
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-gold", value)), CdnBase));
        }

        [Theory]
        [InlineData("#fff\n")]
        [InlineData("#f\0ff")]
        [InlineData("Inter\t")]
        [InlineData("#fff\u007f")]
        public void A_control_character_reports_branding_token_invalid(string value)
        {
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-gold", value)), CdnBase));
        }

        // ── rule: length cap of 64 ───────────────────────────────────────────────────

        [Fact]
        public void A_value_over_64_characters_reports_branding_token_invalid()
        {
            var atCap = "Inter, " + new string('a', 57);   // 64 — a valid font stack
            var overCap = atCap + "a";                     // 65

            Assert.Equal(64, atCap.Length);
            Assert.Null(BrandingPolicy.Validate(WithTokens(("--c-text", atCap)), CdnBase));
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-text", overCap)), CdnBase));
        }

        // ── rule: value SHAPES are whitelisted ───────────────────────────────────────

        [Theory]
        [InlineData("#fff")]
        [InlineData("#7C3AED")]
        [InlineData("#7c3aed80")]
        [InlineData("rgb(124, 58, 237)")]
        [InlineData("rgba(124,58,237,0.5)")]
        [InlineData("rgb(124 58 237 / 50%)")]
        [InlineData("hsl(262, 83%, 58%)")]
        [InlineData("hsla(262deg 83% 58% / .5)")]
        [InlineData("oklch(0.62 0.21 293)")]
        [InlineData("oklch(62% 0.21 293 / 0.8)")]
        [InlineData("12px")]
        [InlineData("1.25rem")]
        [InlineData("0")]
        [InlineData("Inter")]
        [InlineData("Inter, system-ui, sans-serif")]
        [InlineData("\"Segoe UI\", 'Open Sans', sans-serif")]
        public void Whitelisted_value_shapes_are_accepted(string value)
        {
            Assert.True(BrandingPolicy.IsValidTokenValue(value), value);
        }

        [Theory]
        [InlineData("#ff")]                           // not a hex length the ticket allows
        [InlineData("#fffff")]
        [InlineData("#ggg")]
        [InlineData("var(--c-gold)")]                 // no indirection
        [InlineData("calc(1px + 2px)")]
        [InlineData("expression(alert(1))")]
        [InlineData("image-set(\"x.png\" 1x)")]
        [InlineData("rgb(var(--x), 0, 0)")]           // no nesting inside a colour function
        [InlineData("rgb(1,2,3) 0 0 red")]            // trailing junk after a function
        [InlineData("javascript:alert(1)")]
        [InlineData("12")]                            // a length needs a unit
        [InlineData("\"unterminated")]
        [InlineData("")]
        [InlineData("   ")]
        public void Anything_outside_the_whitelisted_shapes_reports_branding_token_invalid(string value)
        {
            Assert.Equal("branding-token-invalid",
                BrandingPolicy.Validate(WithTokens(("--c-gold", value)), CdnBase));
        }

        // ── rule: asset URLs are own-host https or relative ──────────────────────────

        [Theory]
        [InlineData(OwnAsset)]
        [InlineData("https://CDN.example.com/branding/logo.png")] // host compare is case-insensitive
        [InlineData("https://cdn.example.com/a/b%20c.png?v=2")]
        [InlineData("/branding/logo.png")]
        [InlineData("/favicon.ico")]
        [InlineData(null)]                                         // unset — the preset's own asset
        [InlineData("")]
        public void Own_host_https_and_relative_paths_are_accepted(string? url)
        {
            Assert.Null(BrandingPolicy.Validate(WithLogo(url), CdnBase));
        }

        [Theory]
        [InlineData("https://attacker.example/logo.png")]              // third-party origin
        [InlineData("http://cdn.example.com/logo.png")]                // not https
        [InlineData("//attacker.example/logo.png")]                    // protocol-relative
        [InlineData("/\\attacker.example/logo.png")]                   // protocol-relative in disguise
        [InlineData("https://cdn.example.com@attacker.example/x.png")] // userinfo trick
        [InlineData("https://cdn.example.com.attacker.example/x.png")] // suffix trick
        [InlineData("https://cdn.example.com:8443/x.png")]             // own host, other port
        [InlineData("https://attacker.example/?h=cdn.example.com")]
        [InlineData("javascript:alert(1)")]
        [InlineData("data:image/svg+xml,<svg/>")]
        [InlineData("logo.png")]                                        // relative but not rooted
        [InlineData("/logo.png\") background:red")]                     // attribute/CSS breakout
        [InlineData("/logo.png onerror=x")]
        [InlineData("   ")]
        public void Any_other_asset_url_reports_branding_asset_url_invalid(string url)
        {
            Assert.Equal("branding-asset-url-invalid", BrandingPolicy.Validate(WithLogo(url), CdnBase));
        }

        [Fact]
        public void Every_asset_field_is_checked()
        {
            foreach (var set in new System.Action<BrandingModel>[]
                     {
                         b => b.LogoUrl = "https://attacker.example/x.png",
                         b => b.FaviconUrl = "https://attacker.example/x.png",
                         b => b.OgImageUrl = "https://attacker.example/x.png",
                         b => b.HeroImageUrl = "https://attacker.example/x.png",
                         b => b.HeroImageMobileUrl = "https://attacker.example/x.png",
                         b => b.AppleTouchIconUrl = "https://attacker.example/x.png",
                     })
            {
                var model = new MyHubSettingsModel();
                set(model.Branding);
                Assert.Equal("branding-asset-url-invalid", BrandingPolicy.Validate(model, CdnBase));
            }
        }

        [Fact]
        public void With_no_CDN_configured_only_relative_paths_are_accepted()
        {
            Assert.Equal("branding-asset-url-invalid", BrandingPolicy.Validate(WithLogo(OwnAsset), null));
            Assert.Equal("branding-asset-url-invalid", BrandingPolicy.Validate(WithLogo(OwnAsset), ""));
            Assert.Null(BrandingPolicy.Validate(WithLogo("/branding/logo.png"), null));
        }

        // ── the public projection re-checks a hand-edited blob ───────────────────────

        [Fact]
        public void The_public_projection_drops_values_that_would_fail_validation()
        {
            // Provisioning and hand-edits write the jsonb directly, bypassing PUT — an unsafe value there
            // must not reach anonymous visitors.
            var stored = new BrandingModel
            {
                LogoUrl = "https://attacker.example/x.png",
                FaviconUrl = "/favicon.ico",
                TokenOverrides = new Dictionary<string, string>
                {
                    ["--c-gold"] = "url(https://attacker.example/leak)",
                    ["--c-accent"] = "#fff",
                    ["--c-info"] = "#8fbaee"
                },
                Layout = null!,
                ThemePreset = ""
            };

            var projected = BrandingPolicy.ForPublic(stored, CdnBase);

            Assert.Null(projected.LogoUrl);
            Assert.Equal("/favicon.ico", projected.FaviconUrl);
            Assert.Equal(new Dictionary<string, string> { ["--c-info"] = "#8fbaee" }, projected.TokenOverrides);
            Assert.Equal(NavVariant.Sidebar, projected.Layout.Nav);
            Assert.Equal("MyHub", projected.ThemePreset);
        }

        // ── the HTTP boundary ────────────────────────────────────────────────────────

        [Fact]
        public async Task Get_emits_every_layout_enum_as_a_name()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.Branding.Layout = new LayoutModel
                {
                    Nav = NavVariant.Topbar, Library = LibraryVariant.Masonry,
                    Hero = HeroVariant.None, Density = Density.Compact
                };

                var layout = JsonDocument.Parse(await client.GetStringAsync(Route)).RootElement
                    .GetProperty("branding").GetProperty("layout");

                AssertLayoutNames(layout, "Topbar", "Masonry", "None", "Compact");
            }
        }

        [Fact]
        public async Task The_public_config_emits_every_layout_enum_as_a_name()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.Branding.Layout = new LayoutModel
                {
                    Nav = NavVariant.Topbar, Library = LibraryVariant.List,
                    Hero = HeroVariant.Compact, Density = Density.Compact
                };

                var layout = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("branding").GetProperty("layout");

                AssertLayoutNames(layout, "Topbar", "List", "Compact", "Compact");
            }
        }

        [Fact]
        public async Task The_public_config_of_a_default_instance_carries_todays_branding()
        {
            var (server, client, _) = Host();
            using (server)
            {
                var branding = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("branding");

                Assert.Equal("MyHub", branding.GetProperty("themePreset").GetString());
                Assert.Empty(branding.GetProperty("tokenOverrides").EnumerateObject());
                AssertLayoutNames(branding.GetProperty("layout"), "Sidebar", "Grid", "Full", "Comfortable");
            }
        }

        [Fact]
        public async Task The_public_config_exposes_branding_and_no_admin_only_setting()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.Branding.SiteName = "Studio";
                settings.Model.Branding.LogoUrl = OwnAsset;
                settings.Model.Branding.TokenOverrides["--c-gold"] = "#7c3aed";
                settings.Model.Branding.StringOverrides = new Dictionary<string, string> { ["hero.title"] = "Hi" };

                var root = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement;
                var branding = root.GetProperty("branding");

                Assert.Equal("Studio", branding.GetProperty("siteName").GetString());
                Assert.Equal(OwnAsset, branding.GetProperty("logoUrl").GetString());
                Assert.Equal("#7c3aed", branding.GetProperty("tokenOverrides").GetProperty("--c-gold").GetString());
                Assert.Equal("Hi", branding.GetProperty("stringOverrides").GetProperty("hero.title").GetString());

                foreach (var adminOnly in new[]
                         {
                             "calendlyEnabled", "commentsEnabled", "showcaseSeededV1", "aboutSeededV1",
                             "coolingOffSeededV1", "instanceSeedVersion", "webAnalyticsHost", "webAnalyticsWebsiteId",
                             "webAnalyticsMode", "supportedLanguages", "defaultLanguage"
                         })
                {
                    Assert.False(root.TryGetProperty(adminOnly, out _), $"{adminOnly} leaked into /Settings/public");
                }
            }
        }

        [Fact]
        public async Task Put_a_valid_branding_round_trips()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, $$$"""
                    {"branding":{"siteName":"Studio","logoUrl":"{{{OwnAsset}}}","faviconUrl":"/favicon.ico",
                     "themePreset":"MyHub","tokenOverrides":{"--c-gold":"#7c3aed","--c-text":"Inter, sans-serif"},
                     "layout":{"nav":"Topbar","library":"Masonry","hero":"Compact","density":"Compact"},
                     "stringOverrides":{"hero.title":"Witaj"} } }
                    """);

                Assert.Equal(HttpStatusCode.OK, status);
                var saved = settings.Updated!.Branding;
                Assert.Equal("Studio", saved.SiteName);
                Assert.Equal(OwnAsset, saved.LogoUrl);
                Assert.Equal("#7c3aed", saved.TokenOverrides["--c-gold"]);
                Assert.Equal(NavVariant.Topbar, saved.Layout.Nav);
                Assert.Equal(LibraryVariant.Masonry, saved.Layout.Library);
                Assert.Equal(HeroVariant.Compact, saved.Layout.Hero);
                Assert.Equal(Density.Compact, saved.Layout.Density);
                Assert.Equal("Witaj", saved.StringOverrides!["hero.title"]);

                // The echo is what the admin panel puts back into its state — names in, names out.
                var echoed = JsonDocument.Parse(body).RootElement.GetProperty("branding");
                AssertLayoutNames(echoed.GetProperty("layout"), "Topbar", "Masonry", "Compact", "Compact");
                Assert.Equal("Inter, sans-serif",
                    echoed.GetProperty("tokenOverrides").GetProperty("--c-text").GetString());
            }
        }

        [Fact]
        public async Task Put_without_any_branding_still_saves_onto_the_defaults()
        {
            // The payload every EXISTING admin panel sends — it predates branding.
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client,
                    """{"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"None","coolingOffDays":14}""");

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal("MyHub", settings.Updated!.Branding.ThemePreset);
                Assert.Equal(NavVariant.Sidebar, settings.Updated.Branding.Layout.Nav);
            }
        }

        // Off = the course catalogue is not part of this instance. Absent (an older panel, a row stored before
        // the setting existed) = on, as it always was.
        [Theory]
        [InlineData("""{"branding":{"layout":{"nav":"Topbar","showCourses":false}}}""", false)]
        [InlineData("""{"branding":{"layout":{"nav":"Topbar","showCourses":true}}}""", true)]
        [InlineData("""{"branding":{"layout":{"nav":"Topbar"}}}""", true)]
        [InlineData("""{"branding":{}}""", true)]
        public async Task ShowCourses_round_trips_and_reaches_the_public_config(string payload, bool expected)
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, payload);

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(expected, settings.Updated!.Branding.Layout.ShowCourses);
                Assert.Equal(expected, JsonDocument.Parse(body).RootElement
                    .GetProperty("branding").GetProperty("layout").GetProperty("showCourses").GetBoolean());

                settings.Model.Branding = settings.Updated.Branding;
                Assert.Equal(expected, JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("branding").GetProperty("layout").GetProperty("showCourses").GetBoolean());
            }
        }

        [Theory]
        [InlineData("""{"branding":{"tokenOverrides":{"--c-gold":"URL(https://attacker.example/x)"}}}""", "branding-token-invalid")]
        [InlineData("""{"branding":{"tokenOverrides":{"--c-accent":"#fff"}}}""", "branding-unknown-token")]
        [InlineData("""{"branding":{"logoUrl":"https://attacker.example/x.png"}}""", "branding-asset-url-invalid")]
        public async Task Put_an_invalid_branding_is_refused_with_its_code_and_nothing_is_written(string json, string code)
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, json);

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
                Assert.Null(settings.Updated);
            }
        }

        [Fact]
        public async Task Put_rejects_a_layout_name_that_is_not_a_variant()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client, """{"branding":{"layout":{"nav":"Floating"}}}""");

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Null(settings.Updated);
            }
        }

        private static void AssertLayoutNames(JsonElement layout, string nav, string library, string hero, string density)
        {
            // A NUMBER in any of these is the KAN-43 bug: the SPA compares names and falls back to default.
            foreach (var (prop, expected) in new[] { ("nav", nav), ("library", library), ("hero", hero), ("density", density) })
            {
                var value = layout.GetProperty(prop);
                Assert.Equal(JsonValueKind.String, value.ValueKind);
                Assert.Equal(expected, value.GetString());
            }
        }

        // ── host plumbing (same shape as WebAnalyticsSettingsTests) ──────────────────

        private const string Route = "/Settings";
        private const string PublicRoute = "/Settings/public";

        private static (TestServer server, HttpClient client, StubSettings settings) Host()
        {
            var settings = new StubSettings();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    // A bare AddControllers(), deliberately identical to Program.cs.
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(SettingsController).Assembly);
                    services.AddSingleton<ISettingsService>(settings);
                    services.AddSingleton(new R2Options { PublicBaseUrl = CdnBase });
                    services.AddSingleton<MyHub.VideoHosting.Contracts.Infrastructure.Stripe.ICheckoutService>(new StubCheckoutService(paymentsEnabled: false));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, HeaderAuthHandler>("Bearer", o => { });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            var client = server.CreateSpaClient();
            client.DefaultRequestHeaders.Add("Authorization", "Bearer admin");
            return (server, client, settings);
        }

        /// <summary>A request with NO Authorization header — the anonymous SPA before login.</summary>
        private static async Task<string> Anonymous(HttpClient client, string route)
        {
            var res = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, route));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }

        private static async Task<(HttpStatusCode status, string body)> Put(HttpClient client, string json)
        {
            var res = await client.PutAsync(Route, new StringContent(json, Encoding.UTF8, "application/json"));
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        private sealed class StubSettings : ISettingsService
        {
            public MyHubSettingsModel Model = new();
            public MyHubSettingsModel? Updated;

            public MyHubSettingsModel Get() => Model;

            public Task Update(MyHubSettingsModel model)
            {
                Updated = model;
                Model = model;
                return Task.CompletedTask;
            }
        }

        /// <summary>Admin-ness per request from the header — no shared static across parallel test classes.</summary>
        private sealed class HeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public HeaderAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.ContainsKey("Authorization"))
                    return Task.FromResult(AuthenticateResult.NoResult());

                var identity = new ClaimsIdentity(new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, "admin-user-id"),
                    new(ClaimTypes.Role, "admin")
                }, "Test");
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer")));
            }
        }
    }
}
