using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    // Test backfill (batch 3): FilmTileOwnership.StampAsync called directly.
    public class FilmTileOwnershipTests
    {
        private static FilmTileDto Tile() => new(Guid.NewGuid(), "t", "d", "t.jpg", "00:00:05", "2026-12-23", "");

        private static Recorder<IEntitlementRepository> Owning(params Guid[] owned)
        {
            var repo = Recorder<IEntitlementRepository>.Create();
            repo.Returns["GetOwnedVideoIds"] = Task.FromResult<IReadOnlySet<Guid>>(owned.ToHashSet());
            return repo;
        }

        [Fact]
        public async Task StampAsync_marks_exactly_the_owned_tiles_with_one_query_for_the_batch()
        {
            var tiles = new List<FilmTileDto> { Tile(), Tile(), Tile() };
            var repo = Owning(tiles[1].Id);

            await FilmTileOwnership.StampAsync(tiles, "user-1", repo.Proxy);

            Assert.Equal(new[] { false, true, false }, tiles.Select(t => t.Owned));
            var call = Assert.Single(repo.Calls);
            Assert.Equal("user-1", call.Args[0]);
            Assert.Equal(tiles.Select(t => t.Id), (IReadOnlyCollection<Guid>)call.Args[1]!);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task StampAsync_for_an_anonymous_viewer_marks_nothing_and_queries_nothing(string? viewer)
        {
            var tiles = new List<FilmTileDto> { Tile() };
            var repo = Owning(tiles[0].Id);

            await FilmTileOwnership.StampAsync(tiles, viewer, repo.Proxy);

            Assert.False(tiles[0].Owned);
            Assert.Empty(repo.Calls);
        }

        [Fact]
        public async Task StampAsync_of_null_or_empty_tiles_queries_nothing()
        {
            var repo = Owning();

            await FilmTileOwnership.StampAsync(null, "user-1", repo.Proxy);
            await FilmTileOwnership.StampAsync(new List<FilmTileDto>(), "user-1", repo.Proxy);

            Assert.Empty(repo.Calls);
        }

        [Fact]
        public async Task StampAsync_when_nothing_is_owned_leaves_every_tile_unowned()
        {
            var tiles = new List<FilmTileDto> { Tile(), Tile() };

            await FilmTileOwnership.StampAsync(tiles, "user-1", Owning().Proxy);

            Assert.All(tiles, t => Assert.False(t.Owned));
        }

        [Fact]
        public async Task StampAsync_stamps_the_tiles_of_a_sequence_that_is_not_a_list()
        {
            var tiles = new[] { Tile(), Tile() };

            await FilmTileOwnership.StampAsync(tiles.Where(_ => true), "user-1", Owning(tiles[0].Id).Proxy);

            Assert.True(tiles[0].Owned);
            Assert.False(tiles[1].Owned);
        }
    }
}
