using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Regression for BUG-EDITMETADATA-404: FilmsRepository.EditVideoMetadata returned null when
    /// SaveChanges wrote 0 rows, which the controller maps to 404. A save with unchanged Name+Description
    /// is a no-op for EF change tracking (0 rows) but the row EXISTS — so getMetadata returned 200 while
    /// editMetadata falsely returned 404. NULL must mean "no such row", never "nothing changed".
    /// Runs the REAL repository over EF InMemory (the same seam AboutPromoServiceTests uses).
    /// </summary>
    public class EditVideoMetadataTests
    {
        private static readonly Guid VideoId = Guid.Parse("74110d55-0db3-4b53-8ebd-517c405597d0");

        private static AppDbContext NewCtxWithVideo(string name, string description)
        {
            var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = VideoId, Name = name, Description = description, Length = "", ThumbnailName = VideoId + ".jpg",
                BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow, HlsMasterPlaylistPath = $"videos/{VideoId}/master.m3u8",
            });
            ctx.SaveChanges();
            return ctx;
        }

        private static VideoMetadataDto Dto(Guid id, string name, string description) =>
            new(id, name, description, "", $"{id}.jpg", "", DateTimeOffset.UtcNow);

        // 1. The regression itself: submitting the SAME name+description must succeed (non-null), not 404,
        //    and must leave the row intact.
        [Fact]
        public async Task Unchanged_name_and_description_returns_the_dto_and_keeps_the_row()
        {
            using var ctx = NewCtxWithVideo("Meet MyHub - the video platform you own ", "<p>Original</p>");
            var repo = new FilmsRepository(ctx);

            var result = await repo.EditVideoMetadata(
                Dto(VideoId, "Meet MyHub - the video platform you own ", "<p>Original</p>"));

            Assert.NotNull(result); // was null (-> 404) before the fix
            var row = await ctx.VideosMetadata.FindAsync(VideoId);
            Assert.NotNull(row);
            Assert.Equal("Meet MyHub - the video platform you own ", row.Name);
            Assert.Equal("<p>Original</p>", row.Description);
        }

        // 2. A real change persists.
        [Fact]
        public async Task Changed_name_persists_and_returns_the_dto()
        {
            using var ctx = NewCtxWithVideo("Old title", "<p>Old</p>");
            var repo = new FilmsRepository(ctx);

            var result = await repo.EditVideoMetadata(Dto(VideoId, "New title", "<p>New</p>"));

            Assert.NotNull(result);
            var row = await ctx.VideosMetadata.FindAsync(VideoId);
            Assert.Equal("New title", row.Name);
            Assert.Equal("<p>New</p>", row.Description);
        }

        // 3. A genuinely missing row is still null -> the controller's 404 is preserved.
        [Fact]
        public async Task Nonexistent_id_returns_null()
        {
            using var ctx = NewCtxWithVideo("Present", "<p>Present</p>");
            var repo = new FilmsRepository(ctx);

            var result = await repo.EditVideoMetadata(
                Dto(Guid.Parse("00000000-0000-0000-0000-0000000000ff"), "x", "y"));

            Assert.Null(result);
        }
    }
}
