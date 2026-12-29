using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>A stand-in for every enum that still speaks ordinals on this API
    /// (StripeConnectAccountStatus, ContentTargetType, PageRenderMode, …). Its own type, so tightening a
    /// REAL enum's contract later does not have to touch this test.</summary>
    public enum ProbeEnum { Zero = 0, One = 1, Two = 2 }

    public class ProbeResponse
    {
        public ProbeEnum Value { get; set; }
    }

    /// <summary>Test-only, and top-level ON PURPOSE: MVC's default controller discovery skips NESTED
    /// types (TypeInfo.IsPublic is false for them), so a probe nested in the test class is never
    /// routed — it just 404s and the assertion it carries never runs.</summary>
    [ApiController]
    [Route(RouteTemplate)]
    public class EnumWireProbeController : ControllerBase
    {
        public const string RouteTemplate = "/__test/enum-wire-probe";

        [HttpGet]
        public IActionResult Get() => Ok(new ProbeResponse { Value = ProbeEnum.Two });
    }

    // The wire format of /Settings, pinned at the REAL HTTP boundary (KAN-43). Same shape as
    // AdminModerationStatusEndpointTests: self-hosts the controller with a stub service, so no
    // Postgres/Stripe.
    //
    // Why it has to live at this boundary. The bug these tests exist to prevent lives entirely in the
    // SERIALIZER, not in the model: MyHubSettingsModel.CoolingOffMode was correct in C# and correct in
    // storage, and every unit test on it passed, while MVC put an ORDINAL on the wire and the SPA reads
    // a NAME. GET /Settings answered "coolingOffMode": 0 (which the panel could not match, so it
    // displayed None on an instance actually running DelayedAccess) and PUT /Settings rejected the
    // panel's own payload with 400. Nothing below the HTTP boundary can observe that, which is exactly
    // how it survived a green build and a full unit suite.
    //
    // The host below calls a bare services.AddControllers() — deliberately identical to Program.cs — so
    // these tests exercise the production JSON configuration rather than one invented for the test.
    public class SettingsEnumWireFormatTests
    {
        private const string Route = "/Settings";
        private const string PublicRoute = "/Settings/public";
        private const string ProbeRoute = EnumWireProbeController.RouteTemplate;

        private static (TestServer server, HttpClient client, StubSettings settings) Host(bool asAdmin = true)
        {
            var settings = new StubSettings();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers()
                        .AddApplicationPart(typeof(SettingsController).Assembly)
                        // The probe controller below lives in THIS assembly.
                        .AddApplicationPart(typeof(SettingsEnumWireFormatTests).Assembly);
                    services.AddSingleton<ISettingsService>(settings);
                    services.AddSingleton(new R2Options()); // SettingsController's asset-host source
                    services.AddSingleton<MyHub.VideoHosting.Contracts.Infrastructure.Stripe.ICheckoutService>(new StubCheckoutService(paymentsEnabled: false));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Bearer", o => { });
                    TestAuthHandler.IsAdmin = asAdmin;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, server.CreateSpaClient(), settings);
        }

        private static async Task<(HttpStatusCode status, string body)> Put(HttpClient client, string json)
        {
            var res = await client.PutAsync(Route, new StringContent(json, Encoding.UTF8, "application/json"));
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        // ── GET /Settings: the mode crosses the wire as a NAME ───────────────────────

        [Fact]
        public async Task Get_emits_the_cooling_off_mode_as_a_name_not_an_ordinal()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.CoolingOffMode = CoolingOffMode.DelayedAccess;

                var res = await client.GetAsync(Route);
                var body = await res.Content.ReadAsStringAsync();
                var json = JsonDocument.Parse(body).RootElement;
                var mode = json.GetProperty("coolingOffMode");

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                // The assertion that actually fails on a regression: a NUMBER here is the KAN-43 bug.
                Assert.Equal(JsonValueKind.String, mode.ValueKind);
                Assert.Equal("DelayedAccess", mode.GetString());
            }
        }

        [Theory]
        [InlineData(CoolingOffMode.DelayedAccess, "DelayedAccess")]
        [InlineData(CoolingOffMode.ImmediateWithWaiver, "ImmediateWithWaiver")]
        [InlineData(CoolingOffMode.None, "None")]
        public async Task Every_mode_reads_back_as_the_exact_name_the_SPA_matches_on(CoolingOffMode mode, string wire)
        {
            // COOLING_OFF_MODE in the SPA (src/components/Config/coolingOff.js) is a map of these three
            // literals, and CoolingOffSection falls back to None on anything it does not recognise — so a
            // renamed or re-cased member silently turns the admin panel's selector into a lie.
            var (server, client, settings) = Host();
            using (server)
            {
                settings.Model.CoolingOffMode = mode;

                var json = JsonDocument.Parse(await client.GetStringAsync(Route)).RootElement;

                Assert.Equal(wire, json.GetProperty("coolingOffMode").GetString());
            }
        }

        // ── PUT /Settings: a NAME is accepted ────────────────────────────────────────

        [Fact]
        public async Task Put_accepts_the_mode_as_a_name_and_persists_it()
        {
            // Verbatim the payload CoolingOffSection.save() sends (read-modify-write of the full model).
            // Before KAN-43 this was a 400: "The JSON value could not be converted to ... CoolingOffMode".
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, body) = await Put(client, """
                    {"calendlyEnabled":false,"commentsEnabled":true,"coolingOffMode":"DelayedAccess","coolingOffDays":14}
                    """);

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(CoolingOffMode.DelayedAccess, settings.Updated!.CoolingOffMode);
                // The echoed model is what the panel puts straight back into its state — it must speak the
                // same language it just sent, or the next save round-trips a value the selector cannot match.
                Assert.Equal("DelayedAccess", JsonDocument.Parse(body).RootElement
                    .GetProperty("coolingOffMode").GetString());
            }
        }

        [Fact]
        public async Task Put_still_accepts_a_legacy_ordinal()
        {
            // Deliberate: the converter keeps allowIntegerValues (the default). Ordinals are the ONLY
            // thing PUT /Settings accepted before this fix, so refusing them now would break any operator
            // script or harness written against the old contract. This fix only WIDENS what is accepted;
            // it narrows nothing. (Contrast AccessState, which is strict on purpose — there the invalid
            // state has no name, so a bare number must not slip through. All three CoolingOffMode values
            // are valid and named, so that rationale does not apply here.)
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client, """{"coolingOffMode":1,"coolingOffDays":14}""");

                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(CoolingOffMode.ImmediateWithWaiver, settings.Updated!.CoolingOffMode);
            }
        }

        [Fact]
        public async Task Put_rejects_a_name_that_is_not_a_mode()
        {
            var (server, client, settings) = Host();
            using (server)
            {
                var (status, _) = await Put(client, """{"coolingOffMode":"Whatever","coolingOffDays":14}""");

                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Null(settings.Updated); // and nothing was written on the way to the 400
            }
        }

        // ── the public projection is unchanged ───────────────────────────────────────

        [Fact]
        public async Task The_anonymous_public_config_still_reports_the_mode_as_a_name()
        {
            // GET /Settings/public was never affected (it projects .ToString() by hand), and buyer-facing
            // copy has keyed off it all along — pinned here so the narrow fix cannot disturb it.
            var (server, client, settings) = Host(asAdmin: false);
            using (server)
            {
                settings.Model.CoolingOffMode = CoolingOffMode.ImmediateWithWaiver;

                var json = JsonDocument.Parse(await client.GetStringAsync(PublicRoute)).RootElement;

                Assert.Equal("ImmediateWithWaiver", json.GetProperty("coolingOffMode").GetString());
            }
        }

        // ── the fix is NARROW: every other enum still crosses the wire as an ordinal ──

        [Fact]
        public async Task An_unattributed_enum_still_serializes_as_an_ordinal()
        {
            // This is the guard on the SCOPE of the fix, and it is the whole reason KAN-43 was not solved
            // with a global JsonStringEnumConverter on AddControllers().
            //
            // At least one live client reads an MVC enum response POSITIONALLY: ClientApp
            // src/components/Account/AuthContext.js:115 does `switch (connectAccountResult.data)` over the
            // bare cases 0/1/2/3 of StripeConnectAccountStatus (GET /stripeAccounts/IsSetUp), with a
            // `default:` that THROWS. Flipping the global wire format to names sends every admin down that
            // default and breaks the Stripe-onboarding gate — and the ClientApp repo is out of scope here.
            //
            // A global converter also outranks a type-level [JsonConverter] (options.Converters beats the
            // attribute in System.Text.Json), so it would quietly supersede StrictAccessStateConverter on
            // AccessState and restore the integer acceptance that converter exists to forbid.
            //
            // If this test ever fails, the wire format went global: fix AuthContext.js and re-check
            // AccessState's strictness FIRST.
            var (server, client, _) = Host();
            using (server)
            {
                var json = JsonDocument.Parse(await client.GetStringAsync(ProbeRoute)).RootElement;
                var value = json.GetProperty("value");

                Assert.Equal(JsonValueKind.Number, value.ValueKind);
                Assert.Equal(2, value.GetInt32());
            }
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

        private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public static bool IsAdmin = true;

            public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "admin-user-id") };
                if (IsAdmin) claims.Add(new Claim(ClaimTypes.Role, "admin"));
                var identity = new ClaimsIdentity(claims, "Test");
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer")));
            }
        }
    }
}
