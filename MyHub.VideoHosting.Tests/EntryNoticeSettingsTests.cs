using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-129 (B11): the entry-notice slice of the settings model, its write-path validation and its
    // anonymous projection.
    //
    // Same split as BrandingSettingsTests: pure policy rules first, then the REAL HTTP boundary. The
    // validation group is a SECURITY boundary — the notice is admin-supplied text shown to every visitor.
    public class EntryNoticeSettingsTests
    {
        private static LocalizedText Text(string en, string pl) => new() { ["en"] = en, ["pl"] = pl };

        private static MyHubSettingsModel WithNotice(Action<EntryNoticeModel> configure)
        {
            var model = new MyHubSettingsModel();
            configure(model.EntryNotice);
            return model;
        }

        private static void Complete(EntryNoticeModel notice)
        {
            notice.Enabled = true;
            notice.Title = Text("Before you enter", "Zanim wejdziesz");
            notice.Body = Text("First paragraph.\n\nSecond paragraph.", "Pierwszy akapit.\n\nDrugi akapit.");
            notice.AcknowledgeLabel = Text("Enter", "Wejdź");
        }

        // ── defaults: an existing instance is unchanged ──────────────────────────────

        [Fact]
        public void A_fresh_model_has_the_notice_disabled()
        {
            var notice = new MyHubSettingsModel().EntryNotice;

            Assert.False(notice.Enabled);
            Assert.Empty(notice.Title);
            Assert.Empty(notice.Body);
            Assert.Empty(notice.AcknowledgeLabel);
            Assert.Null(notice.DeclineLabel);
            Assert.Null(notice.DeclineRedirectUrl);
            Assert.Null(EntryNoticePolicy.Validate(new MyHubSettingsModel()));
        }

        [Fact]
        public void A_stored_blob_from_before_the_notice_reads_as_disabled()
        {
            // Every live instance's row predates this slice. It must read as "no notice", not null.
            var legacy = """{"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"None","coolingOffDays":14}""";

            var model = JsonSerializer.Deserialize<MyHubSettingsModel>(legacy, SettingsJson.Options)!;

            Assert.NotNull(model.EntryNotice);
            Assert.False(model.EntryNotice.Enabled);
            Assert.Null(EntryNoticePolicy.Validate(model));
            Assert.False(EntryNoticePolicy.ForPublic(model.EntryNotice).Enabled);
        }

        [Fact]
        public void Title_and_body_round_trip_through_storage_in_both_languages()
        {
            var json = JsonSerializer.Serialize(WithNotice(Complete), SettingsJson.Options);
            var back = JsonSerializer.Deserialize<MyHubSettingsModel>(json, SettingsJson.Options)!.EntryNotice;

            Assert.Equal("Before you enter", back.Title.Get("en"));
            Assert.Equal("Zanim wejdziesz", back.Title.Get("pl"));
            Assert.Equal("First paragraph.\n\nSecond paragraph.", back.Body.Get("en"));
            Assert.Equal("Pierwszy akapit.\n\nDrugi akapit.", back.Body.Get("pl"));
            Assert.Equal(json, JsonSerializer.Serialize(
                JsonSerializer.Deserialize<MyHubSettingsModel>(json, SettingsJson.Options), SettingsJson.Options));
        }

        // ── rule: the body is plain text ─────────────────────────────────────────────

        [Theory]
        [InlineData("<script>alert(1)</script>")]
        [InlineData("Hello <SCRIPT src=//x></SCRIPT>")]
        [InlineData("<img src=x onerror=alert(1)>")]
        [InlineData("text <!-- comment -->")]
        [InlineData("closing </p> tag")]
        [InlineData("< script>")]
        [InlineData("bell\u0007")]
        public void A_body_with_markup_or_control_characters_is_refused(string body)
        {
            var model = WithNotice(n => n.Body = LocalizedText.For("en", body));

            Assert.Equal("entrynotice-body-invalid", EntryNoticePolicy.Validate(model));
        }

        [Fact]
        public void A_script_tag_in_the_body_is_refused_with_the_documented_code()
        {
            var model = WithNotice(n => { Complete(n); n.Body["pl"] = "<script>alert(1)</script>"; });

            Assert.Equal(EntryNoticePolicy.BodyInvalidCode, EntryNoticePolicy.Validate(model));
        }

        [Theory]
        [InlineData("First.\n\nSecond.\r\n\r\nThird.")]
        [InlineData("1 < 2 and 3 > 2")]
        [InlineData("We <3 our visitors")]
        [InlineData("\tIndented paragraph")]
        public void Plain_prose_with_paragraphs_is_accepted(string body)
        {
            Assert.True(EntryNoticePolicy.IsValidBody(body));
        }

        [Fact]
        public void An_overlong_body_is_refused()
        {
            Assert.False(EntryNoticePolicy.IsValidBody(new string('a', EntryNoticePolicy.MaxBodyLength + 1)));
            Assert.True(EntryNoticePolicy.IsValidBody(new string('a', EntryNoticePolicy.MaxBodyLength)));
        }

        // ── rule: the decline redirect is https:// or a rooted relative path ─────────

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("JavaScript:alert(1)")]
        [InlineData(" javascript:alert(1)")]
        [InlineData("data:text/html,<script>alert(1)</script>")]
        [InlineData("//attacker.example/")]
        [InlineData("/\\attacker.example/")]
        [InlineData("http://example.com/")]
        [InlineData("https://user:pass@example.com/")]
        [InlineData("goodbye")]
        [InlineData("https://")]
        public void An_unsafe_redirect_is_refused(string url)
        {
            var model = WithNotice(n => n.DeclineRedirectUrl = url);

            Assert.Equal("entrynotice-redirect-invalid", EntryNoticePolicy.Validate(model));
        }

        [Fact]
        public void A_javascript_redirect_is_refused_with_the_documented_code()
        {
            var model = WithNotice(n => { Complete(n); n.DeclineRedirectUrl = "javascript:alert(document.cookie)"; });

            Assert.Equal(EntryNoticePolicy.RedirectInvalidCode, EntryNoticePolicy.Validate(model));
        }

        [Fact]
        public void A_protocol_relative_redirect_is_refused_with_the_documented_code()
        {
            var model = WithNotice(n => { Complete(n); n.DeclineRedirectUrl = "//attacker.example/landing"; });

            Assert.Equal(EntryNoticePolicy.RedirectInvalidCode, EntryNoticePolicy.Validate(model));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("/goodbye")]
        [InlineData("/")]
        [InlineData("/pages/leave?reason=declined#top")]
        [InlineData("https://www.example.com/")]
        [InlineData("https://example.com:8443/path?q=1")]
        public void A_safe_redirect_is_accepted(string? url)
        {
            Assert.True(EntryNoticePolicy.IsValidRedirectUrl(url));
        }

        // ── rule: an enabled notice is complete in every configured language ────────

        [Fact]
        public void A_complete_enabled_notice_is_valid()
        {
            Assert.Null(EntryNoticePolicy.Validate(WithNotice(Complete)));
        }

        [Fact]
        public void An_enabled_notice_missing_a_language_is_refused()
        {
            var model = WithNotice(n => { Complete(n); n.Title.Remove("pl"); });

            Assert.Equal(EntryNoticePolicy.TranslationIncompleteCode, EntryNoticePolicy.Validate(model));
        }

        [Fact]
        public void A_half_translated_decline_label_is_refused_but_an_absent_one_is_fine()
        {
            Assert.Equal(EntryNoticePolicy.TranslationIncompleteCode,
                EntryNoticePolicy.Validate(WithNotice(n => { Complete(n); n.DeclineLabel = LocalizedText.For("en", "Leave"); })));
            Assert.Null(EntryNoticePolicy.Validate(WithNotice(n => { Complete(n); n.DeclineLabel = null; })));
            Assert.Null(EntryNoticePolicy.Validate(WithNotice(n => { Complete(n); n.DeclineLabel = Text("Leave", "Wyjdź"); })));
        }

        [Fact]
        public void A_disabled_draft_may_be_saved_half_written()
        {
            var model = WithNotice(n => n.Title = LocalizedText.For("en", "Draft"));

            Assert.Null(EntryNoticePolicy.Validate(model));
        }

        // ── the public projection ────────────────────────────────────────────────────

        [Fact]
        public void A_disabled_notice_projects_no_draft_text()
        {
            var stored = new EntryNoticeModel { Title = Text("Draft", "Szkic"), Body = Text("b", "b"), Version = 4 };

            var projected = EntryNoticePolicy.ForPublic(stored);

            Assert.False(projected.Enabled);
            Assert.Empty(projected.Title);
            Assert.Empty(projected.Body);
            Assert.Equal(4, projected.Version);
        }

        [Fact]
        public void The_public_projection_drops_values_that_would_fail_validation()
        {
            // Provisioning and hand-edits write the jsonb directly, bypassing PUT.
            var stored = new EntryNoticeModel
            {
                Enabled = true,
                Title = Text("t", "t"),
                Body = Text("<script>alert(1)</script>", "Bezpieczny tekst."),
                AcknowledgeLabel = Text("ok", "ok"),
                DeclineRedirectUrl = "javascript:alert(1)"
            };

            var projected = EntryNoticePolicy.ForPublic(stored);

            Assert.False(projected.Body.Has("en"));
            Assert.Equal("Bezpieczny tekst.", projected.Body.Get("pl"));
            Assert.Null(projected.DeclineRedirectUrl);
        }

        // ── naming: this is an entry notice, never an age gate ──────────────────────

        [Fact]
        public void The_word_age_appears_in_no_identifier_of_the_notice_surface()
        {
            // Whole camel-case words only — "Language", "Message" and "Page" are fine; "Age", "AgeGate",
            // "minAge" are not.
            var word = new Regex("(^|[a-z_])Age([A-Z_]|$)|^age([A-Z_]|$)", RegexOptions.CultureInvariant);
            var names = new List<string> { nameof(MyHubSettingsModel.EntryNotice), nameof(PublicConfigModel.EntryNotice) };
            foreach (var type in new[] { typeof(EntryNoticeModel), typeof(EntryNoticePolicy) })
            {
                names.Add(type.Name);
                names.AddRange(type.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(m => m.Name));
                names.AddRange(type.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                    .Select(f => (string)f.GetRawConstantValue()!));
            }

            foreach (var name in names)
            {
                Assert.DoesNotMatch(word, name);
                Assert.DoesNotContain("age-", name, StringComparison.OrdinalIgnoreCase);
            }

            // And the JSON the API emits.
            var json = JsonSerializer.Serialize(WithNotice(Complete), SettingsJson.Options);
            var notice = JsonDocument.Parse(json).RootElement.GetProperty("entryNotice");
            foreach (var property in notice.EnumerateObject()) Assert.DoesNotMatch(word, property.Name);
        }

        // ── the HTTP boundary ────────────────────────────────────────────────────────

        [Fact]
        public async Task The_public_config_exposes_the_notice_to_an_anonymous_caller()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                Complete(settings.Model.EntryNotice);
                settings.Model.EntryNotice.DeclineLabel = Text("Leave", "Wyjdź");
                settings.Model.EntryNotice.DeclineRedirectUrl = "https://www.example.com/";

                var notice = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("entryNotice");

                Assert.True(notice.GetProperty("enabled").GetBoolean());
                Assert.Equal("Before you enter", notice.GetProperty("title").GetProperty("en").GetString());
                Assert.Equal("Zanim wejdziesz", notice.GetProperty("title").GetProperty("pl").GetString());
                Assert.Equal("Pierwszy akapit.\n\nDrugi akapit.", notice.GetProperty("body").GetProperty("pl").GetString());
                Assert.Equal("Wejdź", notice.GetProperty("acknowledgeLabel").GetProperty("pl").GetString());
                Assert.Equal("Leave", notice.GetProperty("declineLabel").GetProperty("en").GetString());
                Assert.Equal("https://www.example.com/", notice.GetProperty("declineRedirectUrl").GetString());
                Assert.Equal(1, notice.GetProperty("version").GetInt32());
            }
        }

        [Fact]
        public async Task The_public_config_of_a_default_instance_carries_a_disabled_notice()
        {
            var (server, client, _) = Host();
            using (server)
            {
                var notice = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("entryNotice");

                Assert.False(notice.GetProperty("enabled").GetBoolean());
            }
        }

        [Fact]
        public async Task Bumping_the_version_changes_the_projected_value()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                Complete(settings.Model.EntryNotice);
                var before = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("entryNotice").GetProperty("version").GetInt32();

                settings.Model.EntryNotice.Version = before + 1;
                var after = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement
                    .GetProperty("entryNotice").GetProperty("version").GetInt32();

                Assert.Equal(before + 1, after);
            }
        }

        [Fact]
        public async Task Put_a_valid_notice_round_trips_in_both_languages()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, """
                    {"entryNotice":{"enabled":true,
                     "title":{"en":"Before you enter","pl":"Zanim wejdziesz"},
                     "body":{"en":"One.\n\nTwo.","pl":"Jeden.\n\nDwa."},
                     "acknowledgeLabel":{"en":"Enter","pl":"Wejdź"},
                     "declineLabel":{"en":"Leave","pl":"Wyjdź"},
                     "declineRedirectUrl":"/goodbye","version":3}}
                    """);

                Assert.Equal(HttpStatusCode.OK, status);
                var saved = settings.Updated!.EntryNotice;
                Assert.True(saved.Enabled);
                Assert.Equal("Zanim wejdziesz", saved.Title.Get("pl"));
                Assert.Equal("One.\n\nTwo.", saved.Body.Get("en"));
                Assert.Equal("/goodbye", saved.DeclineRedirectUrl);
                Assert.Equal(3, saved.Version);

                var echoed = JsonDocument.Parse(body).RootElement.GetProperty("entryNotice");
                Assert.Equal("Jeden.\n\nDwa.", echoed.GetProperty("body").GetProperty("pl").GetString());
            }
        }

        [Fact]
        public async Task Put_without_any_notice_still_saves_onto_the_disabled_default()
        {
            // The payload every EXISTING admin panel sends — it predates the entry notice.
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client,
                    """{"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"None","coolingOffDays":14}""");

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.False(settings.Updated!.EntryNotice.Enabled);
            }
        }

        [Theory]
        [InlineData("""{"entryNotice":{"declineRedirectUrl":"javascript:alert(1)"}}""", "entrynotice-redirect-invalid")]
        [InlineData("""{"entryNotice":{"declineRedirectUrl":"//attacker.example/"}}""", "entrynotice-redirect-invalid")]
        [InlineData("""{"entryNotice":{"body":{"en":"<script>alert(1)</script>"}}}""", "entrynotice-body-invalid")]
        [InlineData("""{"entryNotice":{"enabled":true,"title":{"en":"t"},"body":{"en":"b"},"acknowledgeLabel":{"en":"ok"}}}""", "entrynotice-translation-incomplete")]
        public async Task Put_an_invalid_notice_is_refused_with_its_code_and_nothing_is_written(string json, string code)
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

        // ── host plumbing (same shape as BrandingSettingsTests) ──────────────────────

        private const string Route = "/Settings";
        private const string PublicRoute = "/Settings/public";

        private static (TestServer server, HttpClient client, StubSettings settings) Host()
        {
            var settings = new StubSettings();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(SettingsController).Assembly);
                    services.AddSingleton<ISettingsService>(settings);
                    services.AddSingleton(new R2Options { PublicBaseUrl = "https://cdn.example.com" });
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

        /// <summary>A request with NO Authorization header — a visitor who has no session yet.</summary>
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
