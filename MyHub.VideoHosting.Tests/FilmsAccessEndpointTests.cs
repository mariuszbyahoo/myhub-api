using MyHub.VideoHosting.Tests.Creator;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Tests
{
    // Integration test for PUT /Films/{id}/access at the REAL HTTP boundary — model binding + [ApiController]
    // validation + StrictAccessStateConverter + the controller's outcome mapping. Pure-function unit tests
    // never cross this boundary, which is exactly where the shipped bug lived (OneTimePrice was implicitly
    // [Required], 400ing every priceless Free/Subscribe save). Self-hosts just the controller with a stub
    // service + test auth, so no Postgres/Rabbit/Stripe/Hangfire (full WebApplicationFactory<Program> boots
    // all of those and isn't reachable from a plain test host).
    public class FilmsAccessEndpointTests : IAsyncLifetime
    {
        private TestServer _server = null!;
        private HttpClient _client = null!;
        private StubAccessService _svc = null!;

        public Task InitializeAsync()
        {
            _svc = new StubAccessService();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(FilmsAccessController).Assembly);
                    services.AddSingleton<IAccessService>(_svc);
                    // Admin callers on arbitrary ids: every id is an existing, unowned film (admin-managed).
                    services.AddSingleton<ICreatorRepository>(new FakeCreatorRepository { AnyFilmExists = true });
                    services.AddSingleton<IFilmsRepository>(new BlobsControllerTests.FakeFilmsRepository());
                    services.AddFilmManagementAuthorization();
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization();
                    // Register under the "Bearer" name because the controller pins
                    // [Authorize(AuthenticationSchemes = "Bearer")].
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAdminAuthHandler>("Bearer", _ => { });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            _server = new TestServer(builder);
            _client = _server.CreateSpaClient();
            return Task.CompletedTask;
        }

        public Task DisposeAsync() { _client?.Dispose(); _server?.Dispose(); return Task.CompletedTask; }

        private Task<HttpResponseMessage> Put(string json) =>
            _client.PutAsync($"/Films/{Guid.NewGuid()}/access",
                new StringContent(json, Encoding.UTF8, "application/json"));

        [Fact]
        public async Task Free_without_a_price_succeeds() // the shipped regression: priceless state must not 400
        {
            var res = await Put("{\"state\":\"Free\"}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(AccessState.Free, _svc.LastState);
        }

        [Fact]
        public async Task Subscribe_without_a_price_succeeds()
        {
            var res = await Put("{\"state\":\"Subscribe\"}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(AccessState.Subscribe, _svc.LastState);
        }

        [Fact]
        public async Task Vod_without_a_price_is_a_400()
        {
            var res = await Put("{\"state\":\"Vod\"}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        [Fact]
        public async Task Vod_with_a_price_succeeds()
        {
            var res = await Put("{\"state\":\"Vod\",\"oneTimePrice\":{\"amount\":1500,\"currency\":\"pln\"}}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(AccessState.Vod, _svc.LastState);
            Assert.NotNull(_svc.LastPrice);
            Assert.Equal(1500, _svc.LastPrice!.Amount);
        }

        [Fact]
        public async Task Vod_below_the_stripe_minimum_is_400_with_a_machine_readable_code() // KAN-69
        {
            _svc.Forced = AccessSetOutcome.PriceBelowStripeMinimum;
            var res = await Put("{\"state\":\"Vod\",\"oneTimePrice\":{\"amount\":150,\"currency\":\"pln\"}}");

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            // A code, not the raw Stripe checkout string the BUYER used to see. The message quotes the
            // floor for the price's own currency, so the admin knows what to type.
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("price-below-stripe-minimum", body.GetProperty("code").GetString());
            Assert.Contains("2.00 PLN", body.GetProperty("message").GetString());
        }

        [Fact]
        public async Task FreeForRegistered_is_bound_and_passed_to_the_service() // KAN-110
        {
            var res = await Put("{\"state\":\"Subscribe\",\"freeForRegistered\":true}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(true, _svc.LastFreeForRegistered);
        }

        [Fact]
        public async Task Omitting_FreeForRegistered_passes_null_so_the_stored_value_is_kept() // KAN-110
        {
            var res = await Put("{\"state\":\"Subscribe\"}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Null(_svc.LastFreeForRegistered);
        }

        [Fact]
        public async Task A_bare_integer_state_is_rejected() // StrictAccessStateConverter, at the HTTP layer
        {
            var res = await Put("{\"state\":0}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // ---------------- test backfill: SetAccess edges ----------------

        [Fact]
        public async Task An_explicit_false_FreeForRegistered_is_passed_as_false_not_null()
        {
            var res = await Put("{\"state\":\"Free\",\"freeForRegistered\":false}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(false, _svc.LastFreeForRegistered);
        }

        [Fact]
        public async Task A_promo_conflict_is_409()
        {
            _svc.Forced = AccessSetOutcome.PromoConflict;
            var res = await Put("{\"state\":\"Vod\",\"oneTimePrice\":{\"amount\":1500,\"currency\":\"pln\"}}");
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains("promo", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task A_provider_failure_is_a_clean_400_naming_the_cause()
        {
            _svc.Throw = new InvalidOperationException("payments disabled");
            var res = await Put("{\"state\":\"Vod\",\"oneTimePrice\":{\"amount\":1500,\"currency\":\"pln\"}}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("Could not apply the access change: payments disabled", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task Subscribe_or_vod_with_a_price_passes_both_through()
        {
            var res = await Put("{\"state\":\"SubscribeOrVod\",\"oneTimePrice\":{\"amount\":200,\"currency\":\"pln\"}}");
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(AccessState.SubscribeOrVod, _svc.LastState);
            Assert.Equal(200, _svc.LastPrice!.Amount);
        }

        // Stub: mirrors the service's price rule (needs a price for Vod/SubscribeOrVod when none exists) so
        // the controller's 204/400 mapping is exercised, without the real repos/Stripe.
        private sealed class StubAccessService : IAccessService
        {
            public AccessState? LastState;
            public OneTimePriceInfo? LastPrice;
            public bool? LastFreeForRegistered;
            /// <summary>Forces a specific outcome, for mappings the stub's own price rule can't produce.</summary>
            public AccessSetOutcome? Forced;
            public Exception? Throw;
            public Task<AccessSetOutcome> SetAccessAsync(Guid videoId, AccessState state, OneTimePriceInfo oneTimePrice, bool? freeForRegistered = null)
            {
                if (Throw != null) throw Throw;
                LastState = state; LastPrice = oneTimePrice; LastFreeForRegistered = freeForRegistered;
                if (Forced.HasValue) return Task.FromResult(Forced.Value);
                bool needsPrice = state == AccessState.Vod || state == AccessState.SubscribeOrVod;
                return Task.FromResult(needsPrice && oneTimePrice == null
                    ? AccessSetOutcome.PriceRequired
                    : AccessSetOutcome.Ok);
            }
        }

        // Always authenticates as an admin so [Authorize(Roles="admin,ADMIN")] passes; auth itself is tested
        // elsewhere — here we test the access endpoint's binding/validation/mapping.
        private sealed class TestAdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public TestAdminAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "admin") }, "Test");
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Test");
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
