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
    // KAN-62, milestone A: the web-analytics CONFIG plane. Inert by default, ships no beacon — injection
    // is milestone B, SPA-side off /Settings/public.
    //
    // Split in two on purpose. The policy group is pure model-level rules (fast, no host). The wire group
    // runs at the REAL HTTP boundary for the same reason SettingsEnumWireFormatTests does: the KAN-43 bug
    // it guards against lived entirely in the serializer — the model was right in C# and right in storage
    // while MVC put an ORDINAL on the wire and the SPA reads a NAME. Nothing below HTTP can observe that,
    // which is how it survived a green build and a full unit suite.
    public class WebAnalyticsSettingsTests
    {
        private const string ValidHost = "stats.example.com";
        private const string ValidWebsiteId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

        // ── normal path: the default posture ─────────────────────────────────────────

        [Fact]
        public void A_fresh_model_is_None_and_not_enabled()
        {
            // The whole safety story of this milestone: a brand-new instance, and any instance that never
            // touched the setting, load no beacon. If this flips, the epic shipped defaulting ON (KAN-37).
            var model = new MyHubSettingsModel();

            Assert.Equal(WebAnalyticsMode.None, model.WebAnalyticsMode);
            Assert.Null(model.WebAnalyticsHost);
            Assert.Null(model.WebAnalyticsWebsiteId);
            Assert.Null(model.WebAnalyticsRequiresConsent); // null = provider default, not "false"
            Assert.False(WebAnalyticsPolicy.IsEnabled(model));
        }

        [Fact]
        public void Mode_None_with_empty_host_and_websiteId_is_valid()
        {
            // The inert default must be SAVEABLE. If this rejected, an admin could not save any OTHER
            // setting on an instance that never configured analytics.
            Assert.Null(WebAnalyticsPolicy.Validate(new MyHubSettingsModel()));
        }

        [Fact]
        public void Mode_None_does_not_validate_the_host_at_all()
        {
            // Flipping Umami -> None with stale values still in the admin form must save cleanly.
            var model = new MyHubSettingsModel
            {
                WebAnalyticsMode = WebAnalyticsMode.None,
                WebAnalyticsHost = "https://nonsense/path",
                WebAnalyticsWebsiteId = "not-a-guid"
            };

            Assert.Null(WebAnalyticsPolicy.Validate(model));
            Assert.False(WebAnalyticsPolicy.IsEnabled(model));
        }

        // ── Enabled is true IFF mode Umami AND host AND websiteId ────────────────────

        [Theory]
        [InlineData(WebAnalyticsMode.Umami, ValidHost, ValidWebsiteId, true)]
        [InlineData(WebAnalyticsMode.None, ValidHost, ValidWebsiteId, false)]   // no provider selected
        [InlineData(WebAnalyticsMode.Umami, null, ValidWebsiteId, false)]        // host missing
        [InlineData(WebAnalyticsMode.Umami, ValidHost, null, false)]             // websiteId missing
        [InlineData(WebAnalyticsMode.Umami, "", ValidWebsiteId, false)]
        [InlineData(WebAnalyticsMode.Umami, ValidHost, "", false)]
        [InlineData(WebAnalyticsMode.Umami, "   ", ValidWebsiteId, false)]       // whitespace is not a value
        [InlineData(WebAnalyticsMode.Umami, null, null, false)]
        public void Enabled_requires_a_provider_and_both_of_its_values(
            WebAnalyticsMode mode, string? host, string? websiteId, bool expected)
        {
            // Deliberately reachable states even though Validate() guards the PUT path: the settings blob
            // is jsonb an operator can hand-edit and provisioning writes directly, so "Umami with a blank
            // host" must read as OFF rather than pointing a beacon at nothing.
            var model = new MyHubSettingsModel
            {
                WebAnalyticsMode = mode,
                WebAnalyticsHost = host,
                WebAnalyticsWebsiteId = websiteId
            };

            Assert.Equal(expected, WebAnalyticsPolicy.IsEnabled(model));
        }

        // ── edge cases: host validation ──────────────────────────────────────────────

        [Theory]
        [InlineData("stats.example.com")]
        [InlineData("umami.sub.domain.example.co.uk")]
        [InlineData("localhost")]                    // single label — a dev instance
        [InlineData("stats-1.example.com")]          // internal hyphens are legal
        [InlineData("STATS.EXAMPLE.COM")]
        public void A_bare_hostname_is_accepted(string host)
        {
            Assert.True(WebAnalyticsPolicy.IsValidHost(host));
        }

        [Theory]
        [InlineData("https://stats.example.com")]    // scheme
        [InlineData("http://stats.example.com")]
        [InlineData("//stats.example.com")]
        [InlineData("stats.example.com/script.js")]  // path
        [InlineData("stats.example.com/")]
        [InlineData("stats.example.com?a=b")]        // query
        [InlineData("stats.example.com#frag")]
        [InlineData("stats.example.com:3000")]       // explicit port is not a BARE hostname
        [InlineData("user@stats.example.com")]       // credentials
        [InlineData("stats example.com")]            // internal whitespace
        [InlineData(" stats.example.com")]           // leading whitespace
        [InlineData("stats.example.com ")]           // trailing whitespace
        [InlineData("stats.example.com.")]           // trailing dot: a second spelling of the same host
        [InlineData("-stats.example.com")]           // label may not start with a hyphen
        [InlineData("stats..example.com")]           // empty label
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void Anything_that_is_not_a_bare_hostname_is_rejected(string? host)
        {
            Assert.False(WebAnalyticsPolicy.IsValidHost(host));
        }

        [Fact]
        public void An_invalid_host_under_Umami_reports_the_documented_code()
        {
            var code = WebAnalyticsPolicy.Validate(new MyHubSettingsModel
            {
                WebAnalyticsMode = WebAnalyticsMode.Umami,
                WebAnalyticsHost = "https://stats.example.com",
                WebAnalyticsWebsiteId = ValidWebsiteId
            });

            Assert.Equal("web-analytics-host-invalid", code);
        }

        // ── edge cases: websiteId validation ─────────────────────────────────────────

        [Theory]
        [InlineData("3f2504e0-4f89-41d3-9a0c-0305e82c3301")]
        [InlineData("3F2504E0-4F89-41D3-9A0C-0305E82C3301")] // case-insensitive
        public void A_canonical_uuid_is_accepted(string websiteId)
        {
            Assert.True(WebAnalyticsPolicy.IsValidWebsiteId(websiteId));
        }

        [Theory]
        [InlineData("not-a-guid")]
        [InlineData("3f2504e04f8941d39a0c0305e82c3301")]        // "N" — not what goes in the script tag
        [InlineData("{3f2504e0-4f89-41d3-9a0c-0305e82c3301}")]  // "B"
        [InlineData("(3f2504e0-4f89-41d3-9a0c-0305e82c3301)")]  // "P"
        [InlineData("3f2504e0-4f89-41d3-9a0c")]                 // truncated
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void Anything_that_is_not_a_canonical_uuid_is_rejected(string? websiteId)
        {
            Assert.False(WebAnalyticsPolicy.IsValidWebsiteId(websiteId));
        }

        [Fact]
        public void An_invalid_websiteId_under_Umami_reports_the_documented_code()
        {
            var code = WebAnalyticsPolicy.Validate(new MyHubSettingsModel
            {
                WebAnalyticsMode = WebAnalyticsMode.Umami,
                WebAnalyticsHost = ValidHost,
                WebAnalyticsWebsiteId = "not-a-guid"
            });

            Assert.Equal("web-analytics-websiteid-invalid", code);
        }

        [Fact]
        public void A_missing_host_under_Umami_is_as_invalid_as_a_malformed_one()
        {
            // Both fields are load-bearing once Umami is selected — they go straight into the script URL.
            var code = WebAnalyticsPolicy.Validate(new MyHubSettingsModel
            {
                WebAnalyticsMode = WebAnalyticsMode.Umami,
                WebAnalyticsWebsiteId = ValidWebsiteId
            });

            Assert.Equal("web-analytics-host-invalid", code);
        }

        // ── the HTTP boundary ────────────────────────────────────────────────────────

        [Fact]
        public async Task Get_emits_the_mode_as_a_name_not_an_ordinal()
        {
            // The KAN-43 regression guard for the NEW enum. A number here means the type-level
            // [JsonConverter] on WebAnalyticsMode was dropped, and the admin panel silently reads OFF on an
            // instance actually running Umami.
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.WebAnalyticsMode = WebAnalyticsMode.Umami;

                var json = JsonDocument.Parse(await client.GetStringAsync(Route)).RootElement;
                var mode = json.GetProperty("webAnalyticsMode");

                Assert.Equal(JsonValueKind.String, mode.ValueKind);
                Assert.Equal("Umami", mode.GetString());
            }
        }

        [Fact]
        public async Task The_public_config_reports_the_mode_as_a_name()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.WebAnalyticsMode = WebAnalyticsMode.Umami;

                var json = JsonDocument.Parse(await Anonymous(client, PublicRoute)).RootElement;
                var mode = json.GetProperty("webAnalytics").GetProperty("mode");

                Assert.Equal(JsonValueKind.String, mode.ValueKind);
                Assert.Equal("Umami", mode.GetString());
            }
        }

        [Fact]
        public async Task The_public_config_of_a_default_instance_is_disabled()
        {
            var (server, client, _) = Host();
            using (server)
            {
                var slice = JsonDocument.Parse(await Anonymous(client, PublicRoute))
                    .RootElement.GetProperty("webAnalytics");

                Assert.Equal("None", slice.GetProperty("mode").GetString());
                Assert.False(slice.GetProperty("enabled").GetBoolean());
            }
        }

        [Fact]
        public async Task The_public_config_exposes_the_slice_and_no_admin_only_setting()
        {
            // The projection is hand-picked precisely so an admin-only setting cannot leak by being added
            // to the model later. Anonymous request: this route is [AllowAnonymous] under a class-level
            // Admin policy, and it must stay reachable without a token.
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.WebAnalyticsMode = WebAnalyticsMode.Umami;
                settings.Model.WebAnalyticsHost = ValidHost;
                settings.Model.WebAnalyticsWebsiteId = ValidWebsiteId;
                settings.Model.WebAnalyticsRequiresConsent = true;

                var body = await Anonymous(client, PublicRoute);
                var root = JsonDocument.Parse(body).RootElement;
                var slice = root.GetProperty("webAnalytics");

                Assert.Equal(ValidHost, slice.GetProperty("host").GetString());
                Assert.Equal(ValidWebsiteId, slice.GetProperty("websiteId").GetString());
                Assert.True(slice.GetProperty("requiresConsent").GetBoolean());
                Assert.True(slice.GetProperty("enabled").GetBoolean());

                // …and nothing else from the settings model rode along.
                foreach (var adminOnly in new[]
                         {
                             "calendlyEnabled", "commentsEnabled", "showcaseSeededV1",
                             "aboutSeededV1", "coolingOffSeededV1", "webAnalyticsHost"
                         })
                {
                    Assert.False(root.TryGetProperty(adminOnly, out _), $"{adminOnly} leaked into /Settings/public");
                }
            }
        }

        [Fact]
        public async Task RequiresConsent_stays_null_when_nobody_has_set_it()
        {
            // null = "use the provider default", which is NOT the same as false. Flattening it here would
            // silently commit every instance to "no consent needed".
            var (server, client, _) = Host();
            using (server)
            {
                var slice = JsonDocument.Parse(await Anonymous(client, PublicRoute))
                    .RootElement.GetProperty("webAnalytics");

                Assert.Equal(JsonValueKind.Null, slice.GetProperty("requiresConsent").ValueKind);
            }
        }

        [Fact]
        public async Task Put_a_valid_Umami_config_round_trips_and_the_public_config_reports_enabled()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, $$"""
                    {"webAnalyticsMode":"Umami","webAnalyticsHost":"{{ValidHost}}",
                     "webAnalyticsWebsiteId":"{{ValidWebsiteId}}","webAnalyticsRequiresConsent":false}
                    """);

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(WebAnalyticsMode.Umami, settings.Updated!.WebAnalyticsMode);
                Assert.Equal(ValidHost, settings.Updated.WebAnalyticsHost);

                // The echoed model is what the admin panel puts straight back into its state, so it must
                // speak the same language it just sent.
                var echoed = JsonDocument.Parse(body).RootElement;
                Assert.Equal("Umami", echoed.GetProperty("webAnalyticsMode").GetString());
                Assert.Equal(ValidHost, echoed.GetProperty("webAnalyticsHost").GetString());
                Assert.Equal(ValidWebsiteId, echoed.GetProperty("webAnalyticsWebsiteId").GetString());

                var slice = JsonDocument.Parse(await Anonymous(client, PublicRoute))
                    .RootElement.GetProperty("webAnalytics");
                Assert.True(slice.GetProperty("enabled").GetBoolean());
                Assert.False(slice.GetProperty("requiresConsent").GetBoolean());
            }
        }

        [Fact]
        public async Task Put_rejects_a_host_with_a_scheme_with_the_documented_code()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, $$"""
                    {"webAnalyticsMode":"Umami","webAnalyticsHost":"https://stats.example.com",
                     "webAnalyticsWebsiteId":"{{ValidWebsiteId}}"}
                    """);

                Assert.Equal(HttpStatusCode.BadRequest, status);
                // adminApi.js surfaces body.code — a generic 400 would show the admin nothing actionable.
                Assert.Equal("web-analytics-host-invalid",
                    JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
                Assert.Null(settings.Updated); // and nothing was written on the way to the 400
            }
        }

        [Theory]
        [InlineData("stats.example.com/script.js")]
        [InlineData("stats example.com")]
        [InlineData("")]
        public async Task Put_rejects_every_non_bare_host_under_Umami(string host)
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, $$"""
                    {"webAnalyticsMode":"Umami","webAnalyticsHost":"{{host}}",
                     "webAnalyticsWebsiteId":"{{ValidWebsiteId}}"}
                    """);

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Equal("web-analytics-host-invalid",
                    JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
                Assert.Null(settings.Updated);
            }
        }

        [Fact]
        public async Task Put_rejects_a_non_guid_websiteId_with_the_documented_code()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, $$"""
                    {"webAnalyticsMode":"Umami","webAnalyticsHost":"{{ValidHost}}",
                     "webAnalyticsWebsiteId":"not-a-guid"}
                    """);

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Equal("web-analytics-websiteid-invalid",
                    JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
                Assert.Null(settings.Updated);
            }
        }

        [Fact]
        public async Task Put_accepts_the_inert_default_with_no_analytics_fields_at_all()
        {
            // The payload every EXISTING admin panel already sends — it predates this milestone and names
            // none of these fields. It must keep saving, landing on the None default.
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client,
                    """{"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"None","coolingOffDays":14}""");

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(WebAnalyticsMode.None, settings.Updated!.WebAnalyticsMode);
                Assert.False(WebAnalyticsPolicy.IsEnabled(settings.Updated));
            }
        }

        [Fact]
        public async Task Put_accepts_mode_None_carrying_stale_values()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client,
                    """{"webAnalyticsMode":"None","webAnalyticsHost":"https://nonsense/path","webAnalyticsWebsiteId":"xxx"}""");

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(WebAnalyticsMode.None, settings.Updated!.WebAnalyticsMode);
            }
        }

        [Fact]
        public async Task Put_rejects_a_mode_name_that_is_not_a_provider()
        {
            // GA4/Plausible are reserved in the design but have no provider — they must not bind.
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client, """{"webAnalyticsMode":"Plausible"}""");

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Null(settings.Updated);
            }
        }

        // ── host plumbing ────────────────────────────────────────────────────────────

        private const string Route = "/Settings";
        private const string PublicRoute = "/Settings/public";

        private static (TestServer server, HttpClient client, StubSettings settings) Host()
        {
            var settings = new StubSettings();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    // A bare AddControllers(), deliberately identical to Program.cs, so these tests
                    // exercise the production JSON configuration rather than one invented for the test.
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(SettingsController).Assembly);
                    services.AddSingleton<ISettingsService>(settings);
                    services.AddSingleton(new R2Options()); // SettingsController's asset-host source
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

        /// <summary>A request with NO Authorization header — the way the anonymous SPA hits
        /// /Settings/public before anyone logs in.</summary>
        private static async Task<string> Anonymous(HttpClient client, string route)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, route);
            var res = await client.SendAsync(request);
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
                Model = model; // the controller echoes Get() back, exactly as production does
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Admin-ness is decided PER REQUEST from the header, not from a static flag: xUnit runs test
        /// classes in parallel, so a shared static would let an anonymous test flip a concurrent admin
        /// test's identity out from under it.
        /// </summary>
        private sealed class HeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public HeaderAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.ContainsKey("Authorization"))
                    return Task.FromResult(AuthenticateResult.NoResult()); // anonymous

                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, "admin-user-id"),
                    new(ClaimTypes.Role, "admin")
                };
                var identity = new ClaimsIdentity(claims, "Test");
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer")));
            }
        }
    }
}
