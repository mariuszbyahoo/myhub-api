using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Collections;
using MyHub.VideoHosting.DTOs.Films;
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
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    // Integration test for /Collections at the REAL HTTP boundary: [ApiController] binding, the admin
    // gate (JwtBearer + AdminPolicy), [AllowAnonymous] on the reads, and the controller's outcome->status
    // mapping. Self-hosts just the controller with a stub service + a switchable test auth handler (admin
    // vs anonymous), so no Postgres/Rabbit/Stripe. Same shape as FilmsAccessEndpointTests.
    public class CollectionsControllerTests
    {
        private static (TestServer server, HttpClient client, StubCollectionService svc) Host(bool asAdmin)
        {
            var svc = new StubCollectionService();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(CollectionsController).Assembly);
                    services.AddSingleton<ICollectionService>(svc);
                    services.AddSingleton(new R2Options()); // empty PublicBaseUrl -> ThumbnailUrl null
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o =>
                        o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Bearer",
                            o => { });
                    // Communicate the desired identity to the handler via a static flag.
                    TestAuthHandler.AsAdmin = asAdmin;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, server.CreateSpaClient(), svc);
        }

        private static StringContent Json(string s) => new StringContent(s, Encoding.UTF8, "application/json");

        // ── Admin path: outcome -> status mapping ────────────────────────────────────────────────────

        [Fact]
        public async Task Admin_can_list_collections()
        {
            var (server, client, _) = Host(asAdmin: true);
            using (server)
            {
                var res = await client.GetAsync("/Collections");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }
        }

        [Fact]
        public async Task Create_without_a_name_is_400()
        {
            var (server, client, _) = Host(asAdmin: true);
            using (server)
            {
                var res = await client.PostAsync("/Collections", Json("{\"description\":\"x\"}"));
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }
        }

        [Fact]
        public async Task Create_with_a_name_is_201()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                var res = await client.PostAsync("/Collections", Json("{\"name\":\"Course A\",\"description\":\"d\"}"));
                Assert.Equal(HttpStatusCode.Created, res.StatusCode);
                Assert.Equal("Course A", svc.LastCreatedName);
            }
        }

        [Fact]
        public async Task Set_price_PriceRequired_maps_to_400()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.PriceRequired;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"currency\":\"pln\"}"));
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }
        }

        [Fact]
        public async Task Set_price_PaymentsNotConfigured_maps_to_400()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.PaymentsNotConfigured;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":4900,\"currency\":\"pln\"}"));
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }
        }

        [Fact]
        public async Task Set_price_with_amount_is_204()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.Ok;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":4900,\"currency\":\"pln\"}"));
                Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
                Assert.Equal(4900, svc.LastPrice!.Amount);
            }
        }

        [Fact]
        public async Task Set_price_below_the_stripe_minimum_is_400_with_a_machine_readable_code()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.PriceBelowStripeMinimum;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":150,\"currency\":\"pln\"}"));

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                // A code, not a raw provider string: the panel switches on body.code, the same convention
                // as AdminAnnouncementsController. The message names the floor so the admin can act on it.
                var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("price-below-stripe-minimum", body.GetProperty("code").GetString());
                Assert.Contains("2.00 PLN", body.GetProperty("message").GetString());
            }
        }

        [Fact]
        public async Task Set_price_on_missing_collection_is_404()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.NotFound;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":4900,\"currency\":\"pln\"}"));
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }
        }

        [Fact]
        public async Task Assign_missing_video_is_404()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.AssignResult = CollectionAssignOutcome.VideoNotFound;
                var res = await client.PostAsync($"/Collections/{Guid.NewGuid()}/videos/{Guid.NewGuid()}", Json("{}"));
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }
        }

        [Fact]
        public async Task Assign_ok_is_204()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.AssignResult = CollectionAssignOutcome.Ok;
                var res = await client.PostAsync($"/Collections/{Guid.NewGuid()}/videos/{Guid.NewGuid()}", Json("{}"));
                Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            }
        }

        // ── The admin gate ───────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Anonymous_can_read_the_catalogue()
        {
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                var res = await client.GetAsync("/Collections");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode); // [AllowAnonymous]
            }
        }

        [Fact]
        public async Task Anonymous_cannot_create_a_collection()
        {
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                var res = await client.PostAsync("/Collections", Json("{\"name\":\"X\"}"));
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }
        }

        [Fact]
        public async Task Anonymous_cannot_set_a_price()
        {
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":100,\"currency\":\"pln\"}"));
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }
        }

        // ── test backfill: SetPrice edges, RemovePrice ───────────────────────────────────────────────

        [Fact]
        public async Task Set_price_when_the_provider_throws_is_a_clean_400_naming_the_cause()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.Throw = new InvalidOperationException("merchant not onboarded");
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":4900,\"currency\":\"pln\"}"));

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Contains("Could not set the collection price: merchant not onboarded", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task Set_price_below_the_minimum_in_an_unlisted_currency_answers_with_the_code_and_a_generic_message()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.PriceBelowStripeMinimum;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":1,\"currency\":\"xyz\"}"));

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("price-below-stripe-minimum", body.GetProperty("code").GetString());
                Assert.Equal("The price is below the minimum Stripe will charge for this currency.", body.GetProperty("message").GetString());
            }
        }

        [Fact]
        public async Task Set_price_with_an_amount_of_zero_reaches_the_service_unchanged()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.SetPriceResult = CollectionSetPriceOutcome.PriceRequired;
                var res = await client.PutAsync($"/Collections/{Guid.NewGuid()}/price", Json("{\"amount\":0,\"currency\":\"pln\"}"));

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal(0, svc.LastPrice!.Amount);
            }
        }

        [Fact]
        public async Task Remove_price_is_204_for_the_routed_collection()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                var id = Guid.NewGuid();
                var res = await client.DeleteAsync($"/Collections/{id}/price");

                Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
                Assert.Equal(id, svc.LastRemovedPrice);
            }
        }

        [Fact]
        public async Task Remove_price_on_a_missing_collection_is_404()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.RemovePriceResult = false;
                var res = await client.DeleteAsync($"/Collections/{Guid.NewGuid()}/price");

                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
                Assert.Contains("Collection not found", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task Anonymous_cannot_remove_a_price()
        {
            var (server, client, svc) = Host(asAdmin: false);
            using (server)
            {
                var res = await client.DeleteAsync($"/Collections/{Guid.NewGuid()}/price");

                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
                Assert.Null(svc.LastRemovedPrice);
            }
        }

        [Fact]
        public async Task Remove_price_when_the_provider_throws_is_a_clean_400()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.Throw = new InvalidOperationException("stripe unavailable");
                var res = await client.DeleteAsync($"/Collections/{Guid.NewGuid()}/price");

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Contains("Could not remove the collection price: stripe unavailable", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task Remove_price_with_a_non_guid_id_does_not_reach_the_action()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                var res = await client.DeleteAsync("/Collections/not-a-guid/price");

                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
                Assert.Null(svc.LastRemovedPrice);
            }
        }

        private sealed class StubCollectionService : ICollectionService
        {
            public string? LastCreatedName;
            public OneTimePriceInfo? LastPrice;
            public CollectionSetPriceOutcome SetPriceResult = CollectionSetPriceOutcome.Ok;
            public CollectionAssignOutcome AssignResult = CollectionAssignOutcome.Ok;

            public Task<CollectionDto> CreateAsync(string name, string description)
            {
                LastCreatedName = name;
                return Task.FromResult(new CollectionDto { Id = Guid.NewGuid(), Name = name, Description = description });
            }
            public Task<IReadOnlyList<CollectionDto>> GetAllAsync() =>
                Task.FromResult((IReadOnlyList<CollectionDto>)new List<CollectionDto>());
            public Task<CollectionDetailsDto?> GetByIdAsync(Guid id) =>
                Task.FromResult<CollectionDetailsDto?>(new CollectionDetailsDto { Id = id, Name = "C" });
            public Task<bool> RenameAsync(Guid id, string name, string description) => Task.FromResult(true);
            public Task<bool> DeleteAsync(Guid id) => Task.FromResult(true);
            public Task<CollectionAssignOutcome> AssignVideoAsync(Guid collectionId, Guid videoId) => Task.FromResult(AssignResult);
            public Task<CollectionAssignOutcome> UnassignVideoAsync(Guid collectionId, Guid videoId) => Task.FromResult(AssignResult);
            public Task<CollectionSetPriceOutcome> SetPriceAsync(Guid collectionId, OneTimePriceInfo price)
            {
                LastPrice = price;
                if (Throw != null) throw Throw;
                return Task.FromResult(SetPriceResult);
            }
            public bool RemovePriceResult = true;
            public Exception? Throw;
            public Guid? LastRemovedPrice;
            public Task<bool> RemovePriceAsync(Guid collectionId)
            {
                LastRemovedPrice = collectionId;
                if (Throw != null) throw Throw;
                return Task.FromResult(RemovePriceResult);
            }
        }

        // Authenticates as admin or as no one, per the static flag set at host build time.
        private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public static bool AsAdmin;
            public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!AsAdmin) return Task.FromResult(AuthenticateResult.NoResult());
                var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "admin") }, "Test");
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer");
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
