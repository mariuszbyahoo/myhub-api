using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // /Merchant at the HTTP boundary (same shape as CollectionsControllerTests): admin-only (any case of "admin"),
    // SPA origin + X-CSRF required, the service result passed through.
    public class MerchantControllerTests
    {
        private static MerchantDto Merchant() => new(1, "Creative Cookies", "PL1234567890", "Prosta", "1", null, "00-001", "Warszawa", "PL", false);

        private static (TestServer server, HttpClient client, StubMerchantService svc) Host(string? role, bool spaHeaders = true)
        {
            var svc = new StubMerchantService();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(MerchantController).Assembly);
                    services.AddSingleton<IMerchantService>(svc);
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, RoleAuthHandler>("Bearer", _ => { });
                    RoleAuthHandler.Role = role;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, spaHeaders ? server.CreateSpaClient() : server.CreateClient(), svc);
        }

        private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

        // ---------------------------------------------------------------- GetMerchant

        [Fact]
        public async Task GetMerchant_returns_the_stored_merchant_to_an_admin()
        {
            var (server, client, svc) = Host("admin");
            using (server)
            {
                svc.Stored = Merchant();
                var res = await client.GetAsync("/Merchant");

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("Creative Cookies", body.GetProperty("companyName").GetString());
                Assert.Equal("PL1234567890", body.GetProperty("companyTaxId").GetString());
            }
        }

        [Fact]
        public async Task GetMerchant_is_401_for_an_anonymous_caller()
        {
            var (server, client, svc) = Host(role: null);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/Merchant")).StatusCode);
                Assert.Equal(0, svc.Reads);
            }
        }

        [Fact]
        public async Task GetMerchant_is_403_for_a_subscriber()
        {
            var (server, client, svc) = Host("subscriber");
            using (server)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Merchant")).StatusCode);
                Assert.Equal(0, svc.Reads);
            }
        }

        [Fact]
        public async Task GetMerchant_without_a_merchant_is_204_which_the_spa_reads_as_none()
        {
            var (server, client, _) = Host("admin");
            using (server)
            {
                var res = await client.GetAsync("/Merchant");

                Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
                Assert.Empty(await res.Content.ReadAsStringAsync());
            }
        }

        [Theory]
        [InlineData("Admin")]
        [InlineData("ADMIN")]
        public async Task GetMerchant_accepts_the_admin_role_in_the_other_listed_spellings(string role)
        {
            var (server, client, svc) = Host(role);
            using (server)
            {
                svc.Stored = Merchant();
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Merchant")).StatusCode);
            }
        }

        // ---------------------------------------------------------------- UpsertMerchant

        [Fact]
        public async Task UpsertMerchant_passes_the_merchant_to_the_service_and_returns_its_result()
        {
            var (server, client, svc) = Host("admin");
            using (server)
            {
                svc.UpsertResult = 1;
                var res = await client.PutAsync("/Merchant", Json(Merchant()));

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("1", await res.Content.ReadAsStringAsync());
                Assert.Equal("Warszawa", svc.LastUpsert!.City);
            }
        }

        [Fact]
        public async Task UpsertMerchant_from_a_foreign_origin_is_403_and_writes_nothing()
        {
            var (server, client, svc) = Host("admin", spaHeaders: false);
            using (server)
            {
                var req = new HttpRequestMessage(HttpMethod.Put, "/Merchant") { Content = Json(Merchant()) };
                req.Headers.Add("Origin", "https://evil.test");
                req.Headers.Add("X-CSRF", "1");

                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
                Assert.Null(svc.LastUpsert);
            }
        }

        [Fact]
        public async Task UpsertMerchant_is_403_for_a_subscriber_and_writes_nothing()
        {
            var (server, client, svc) = Host("subscriber");
            using (server)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync("/Merchant", Json(Merchant()))).StatusCode);
                Assert.Null(svc.LastUpsert);
            }
        }

        [Fact]
        public async Task UpsertMerchant_with_a_null_body_is_400_and_writes_nothing()
        {
            var (server, client, svc) = Host("admin");
            using (server)
            {
                var res = await client.PutAsync("/Merchant", new StringContent("null", Encoding.UTF8, "application/json"));

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Null(svc.LastUpsert);
            }
        }

        [Fact]
        public async Task UpsertMerchant_with_no_rows_changed_still_answers_200_with_zero()
        {
            var (server, client, _) = Host("admin");
            using (server)
            {
                var res = await client.PutAsync("/Merchant", Json(Merchant()));

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("0", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task UpsertMerchant_keeps_an_optional_apartment_number_and_vat_flag()
        {
            var (server, client, svc) = Host("admin");
            using (server)
            {
                var merchant = Merchant();
                merchant.AppartmentNo = 12;
                merchant.IsVATExempt = true;
                await client.PutAsync("/Merchant", Json(merchant));

                Assert.Equal(12, svc.LastUpsert!.AppartmentNo);
                Assert.True(svc.LastUpsert.IsVATExempt);
            }
        }

        private sealed class StubMerchantService : IMerchantService
        {
            public MerchantDto? Stored;
            public MerchantDto? LastUpsert;
            public int UpsertResult;
            public int Reads;

            public Task<MerchantDto?> GetMerchant()
            {
                Reads++;
                return Task.FromResult(Stored);
            }

            public Task<int> UpsertMerchant(MerchantDto newMerchant)
            {
                LastUpsert = newMerchant;
                return Task.FromResult(UpsertResult);
            }
        }

        private sealed class RoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public static string? Role;
            public RoleAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : base(o, l, e) { }
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Role == null) return Task.FromResult(AuthenticateResult.NoResult());
                var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, Role) }, "Test");
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer")));
            }
        }
    }
}
