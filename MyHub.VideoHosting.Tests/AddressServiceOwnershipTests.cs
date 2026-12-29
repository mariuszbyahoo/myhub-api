using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-147: UpsertAddress chose the row to update purely by the body's id, so any authenticated user
    // could overwrite (and reassign) another user's invoice address. It must now only update a row the
    // acting user owns; an unknown or foreign id returns 0 (callers answer 404) and changes nothing.
    public class AddressServiceOwnershipTests
    {
        private const string OwnerId = "aaaaaaaa-0000-0000-0000-000000000001";
        private const string OtherId = "bbbbbbbb-0000-0000-0000-000000000002";

        private static AppDbContext NewCtx() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static InvoiceAddressDto Dto(Guid id, string street, string userId) =>
            new(id, "Jan", "Kowalski", street, "12A", 4, "00-001", "Warszawa", "Polska", userId);

        [Fact]
        public async Task Empty_id_creates_the_callers_address()
        {
            using var ctx = NewCtx();
            var sut = new AddressService(new AddressRepository(ctx));

            Assert.Equal(1, await sut.UpsertAddress(Dto(Guid.Empty, "Testowa", OwnerId)));

            Assert.Equal(OwnerId, ctx.Addresses.Single().UserId);
        }

        [Fact]
        public async Task Owner_updates_their_own_row()
        {
            using var ctx = NewCtx();
            var sut = new AddressService(new AddressRepository(ctx));
            await sut.UpsertAddress(Dto(Guid.Empty, "Testowa", OwnerId));
            var id = ctx.Addresses.Single().Id;

            // Upper-case id from a token still matches the lower-case stored owner.
            Assert.Equal(1, await sut.UpsertAddress(Dto(id, "Zmieniona", OwnerId.ToUpperInvariant())));

            Assert.Equal("Zmieniona", ctx.Addresses.AsNoTracking().Single().Street);
        }

        [Fact]
        public async Task Another_user_gets_0_and_the_row_is_unchanged()
        {
            using var ctx = NewCtx();
            var sut = new AddressService(new AddressRepository(ctx));
            await sut.UpsertAddress(Dto(Guid.Empty, "Testowa", OwnerId));
            var id = ctx.Addresses.Single().Id;

            Assert.Equal(0, await sut.UpsertAddress(Dto(id, "Przejeta", OtherId)));

            var row = ctx.Addresses.AsNoTracking().Single();
            Assert.Equal("Testowa", row.Street);
            Assert.Equal(OwnerId, row.UserId);
        }

        [Fact]
        public async Task Unknown_id_gets_0_and_inserts_nothing()
        {
            using var ctx = NewCtx();
            var sut = new AddressService(new AddressRepository(ctx));

            Assert.Equal(0, await sut.UpsertAddress(Dto(Guid.NewGuid(), "Testowa", OwnerId)));

            Assert.Empty(ctx.Addresses);
        }
    }
}
