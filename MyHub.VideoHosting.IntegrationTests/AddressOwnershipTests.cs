using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-147 at the HTTP boundary: PUT /Address picks the row by the body's id, so it must verify the
    // row belongs to the caller. Another user's id (or an unknown id) -> 404, and the row is untouched.
    [Collection("app")]
    public class AddressOwnershipTests
    {
        private readonly AppFixture _app;
        public AddressOwnershipTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Owner_can_create_then_update_their_own_address()
        {
            var (userId, token) = await SeedUserAsync();

            var create = await PutAsync(token, Body(Guid.Empty, "Testowa"));
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var addressId = await AddressIdOfAsync(userId);

            var update = await PutAsync(token, Body(addressId, "Zmieniona"));
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);

            Assert.Equal("Zmieniona", await StreetOfAsync(addressId));
        }

        [Fact]
        public async Task Another_user_cannot_overwrite_the_address_and_gets_404()
        {
            var (ownerId, ownerToken) = await SeedUserAsync();
            var (_, attackerToken) = await SeedUserAsync();

            Assert.Equal(HttpStatusCode.OK, (await PutAsync(ownerToken, Body(Guid.Empty, "Testowa"))).StatusCode);
            var addressId = await AddressIdOfAsync(ownerId);

            var res = await PutAsync(attackerToken, Body(addressId, "Przejeta"));

            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Addresses.AsNoTracking().SingleAsync(a => a.Id == addressId);
            Assert.Equal("Testowa", row.Street);
            Assert.Equal(ownerId, row.UserId);
        }

        [Fact]
        public async Task Unknown_address_id_is_404_like_a_foreign_one()
        {
            var (userId, token) = await SeedUserAsync();

            var res = await PutAsync(token, Body(Guid.NewGuid(), "Testowa"));

            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Addresses.AnyAsync(a => a.UserId == userId));
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private Task<HttpResponseMessage> PutAsync(string token, object body)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, "/Address") { Content = JsonContent.Create(body) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _app.Client.SendAsync(req);
        }

        private static object Body(Guid id, string street) => new
        {
            id,
            userId = "ignored",
            firstName = "Jan",
            lastName = "Kowalski",
            street,
            houseNo = "12A",
            appartmentNo = 4,
            postCode = "00-001",
            city = "Warszawa",
            country = "Polska",
        };

        private async Task<Guid> AddressIdOfAsync(string userId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (await db.Addresses.AsNoTracking().SingleAsync(a => a.UserId == userId)).Id;
        }

        private async Task<string> StreetOfAsync(Guid addressId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (await db.Addresses.AsNoTracking().SingleAsync(a => a.Id == addressId)).Street;
        }

        // A registered non-admin user. Returns their (lower-case) id and a stac for them.
        private async Task<(string UserId, string Token)> SeedUserAsync()
        {
            var email = $"address-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var u = new MyHubUser { UserName = email, Email = email };
            Assert.True((await users.CreateAsync(u, "Address!2026")).Succeeded);
            return (u.Id.ToLowerInvariant(), _app.MintToken("subscriber", email, u.Id));
        }
    }
}
