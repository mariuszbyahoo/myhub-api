using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-110. The access service is the sole writer of FreeForRegistered, via PUT /Films/{id}/access. Covers
    // the write path over the REAL FilmsRepository: an explicit value is persisted and surfaced on the DTO,
    // and an omitted (null) value leaves the stored flag alone so an older admin client cannot clear it.
    public class FreeForRegisteredAccessServiceTests
    {
        [Fact]
        public async Task SetAccess_persists_FreeForRegistered_and_the_dto_mirrors_it()
        {
            using var ctx = NewContext();
            var videoId = AddVideo(ctx);
            var access = NewAccessService(ctx);

            Assert.Equal(AccessSetOutcome.Ok, await access.SetAccessAsync(videoId, AccessState.Subscribe, null!, freeForRegistered: true));

            Assert.True((await ctx.VideosMetadata.AsNoTracking().SingleAsync(v => v.Id == videoId)).FreeForRegistered);
            Assert.True((await new FilmsRepository(ctx).GetVideoMetadata(videoId)).FreeForRegistered);
            var tile = Assert.Single((await new FilmsRepository(ctx).GetFilmsPaginatedResult(null!, 1, 10)).Films);
            Assert.True(tile.FreeForRegistered);

            Assert.Equal(AccessSetOutcome.Ok, await access.SetAccessAsync(videoId, AccessState.Subscribe, null!, freeForRegistered: false));
            Assert.False((await ctx.VideosMetadata.AsNoTracking().SingleAsync(v => v.Id == videoId)).FreeForRegistered);
        }

        [Fact]
        public async Task SetAccess_without_the_flag_keeps_the_stored_value()
        {
            using var ctx = NewContext();
            var videoId = AddVideo(ctx);
            var access = NewAccessService(ctx);

            await access.SetAccessAsync(videoId, AccessState.Subscribe, null!, freeForRegistered: true);
            // A state change that omits the flag (older client) must not silently clear it.
            Assert.Equal(AccessSetOutcome.Ok, await access.SetAccessAsync(videoId, AccessState.Free, null!));

            var row = await ctx.VideosMetadata.AsNoTracking().SingleAsync(v => v.Id == videoId);
            Assert.True(row.IsPublic);
            Assert.True(row.FreeForRegistered);
        }

        // Stripe + plan service are null!: priceless states never reach them.
        private static AccessService NewAccessService(AppDbContext ctx) =>
            new(new FilmsRepository(ctx), new ContentPriceRepository(ctx), null!, null!,
                new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

        private static AppDbContext NewContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static Guid AddVideo(AppDbContext ctx)
        {
            var id = Guid.NewGuid();
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = id,
                Name = "v-" + id,
                Description = "d",
                Length = "00:00:05",
                ThumbnailName = id + ".jpg",
                BlobUrl = "",
                CreatedOn = DateTimeOffset.UtcNow,
                HlsMasterPlaylistPath = $"videos/{id}/master.m3u8",
            });
            ctx.SaveChanges();
            return id;
        }
    }
}
