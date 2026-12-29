using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The server-computed, collection-aware `owned` flag on the video-list tiles (KAN-75). The SPA used to
    /// know only DIRECT per-video entitlements, so a video owned through a purchased COLLECTION rendered a
    /// lock and no "Purchased" label even though it played. These pin the flag's exact meaning:
    /// "a non-withdrawn entitlement covering this video exists", direct OR via collection — deliberately
    /// INDEPENDENT of AccessFromUtc, so a cooling-off purchase is owned (purchased) while still not
    /// playable. Real FilmsRepository/EntitlementRepository over EF, asserted through FilmService so the
    /// flag is proven on the DTO the endpoint actually returns.
    /// </summary>
    public class VideoListOwnershipTests
    {
        private const string User = "buyer-1";

        private static AppDbContext NewContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            return new AppDbContext(options);
        }

        // The storage resolver is never touched by the listing path, hence null.
        private static FilmService Service(AppDbContext ctx)
            => new FilmService(new FilmsRepository(ctx), null!, new EntitlementRepository(ctx));

        private static Guid AddVideo(AppDbContext ctx, Guid? collectionId = null)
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
                CollectionId = collectionId,
            });
            ctx.SaveChanges();
            return id;
        }

        private static Guid AddCollection(AppDbContext ctx)
        {
            var id = Guid.NewGuid();
            ctx.Collections.Add(new Collection { Id = id, Name = "C-" + id, Description = "d" });
            ctx.SaveChanges();
            return id;
        }

        private static async Task<Dictionary<Guid, bool>> OwnedByVideo(AppDbContext ctx, string? viewerUserId)
        {
            var page = await Service(ctx).GetFilmsPaginatedResult("", 1, 50, viewerUserId: viewerUserId);
            return page.Films.ToDictionary(f => f.Id, f => f.Owned);
        }

        [Fact]
        public async Task Direct_video_entitlement_marks_only_that_video_owned()
        {
            using var ctx = NewContext();
            var owned = AddVideo(ctx);
            var other = AddVideo(ctx);
            await new EntitlementRepository(ctx)
                .AddEntitlement(User, ContentTargetType.Video, owned, "price_x", "pi_x", DateTime.UtcNow.AddDays(-1));

            var flags = await OwnedByVideo(ctx, User);
            Assert.True(flags[owned]);
            Assert.False(flags[other]);
        }

        [Fact]
        public async Task Video_inside_an_owned_collection_is_owned_and_one_outside_it_is_not()
        {
            using var ctx = NewContext();
            var coll = AddCollection(ctx);
            var inCollection = AddVideo(ctx, coll);
            var alsoInCollection = AddVideo(ctx, coll);
            var ungrouped = AddVideo(ctx);
            await new EntitlementRepository(ctx)
                .AddEntitlement(User, ContentTargetType.Collection, coll, "price_c", "pi_c", DateTime.UtcNow.AddDays(-1));

            var flags = await OwnedByVideo(ctx, User);
            // The single collection entitlement fans out to every member video...
            Assert.True(flags[inCollection]);
            Assert.True(flags[alsoInCollection]);
            // ...and never to a video outside it (the pinned null-collection rule).
            Assert.False(flags[ungrouped]);
        }

        [Fact]
        public async Task Video_in_a_collection_the_viewer_does_not_own_is_not_owned()
        {
            using var ctx = NewContext();
            var ownedColl = AddCollection(ctx);
            var otherColl = AddCollection(ctx);
            var mine = AddVideo(ctx, ownedColl);
            var theirs = AddVideo(ctx, otherColl);
            await new EntitlementRepository(ctx)
                .AddEntitlement(User, ContentTargetType.Collection, ownedColl, "price_c", "pi_c", DateTime.UtcNow.AddDays(-1));

            var flags = await OwnedByVideo(ctx, User);
            Assert.True(flags[mine]);
            Assert.False(flags[theirs]);
        }

        [Fact]
        public async Task Withdrawn_entitlement_does_not_count_as_owned()
        {
            using var ctx = NewContext();
            var coll = AddCollection(ctx);
            var byVideo = AddVideo(ctx);
            var byCollection = AddVideo(ctx, coll);
            var repo = new EntitlementRepository(ctx);
            var videoGrant = await repo.AddEntitlement(User, ContentTargetType.Video, byVideo, "price_x", "pi_x", DateTime.UtcNow.AddDays(-1));
            var collGrant = await repo.AddEntitlement(User, ContentTargetType.Collection, coll, "price_c", "pi_c", DateTime.UtcNow.AddDays(-1));
            Assert.True(await repo.MarkWithdrawn(videoGrant, DateTime.UtcNow));
            Assert.True(await repo.MarkWithdrawn(collGrant, DateTime.UtcNow));

            // A refunded purchase is not ownership — on either path.
            var flags = await OwnedByVideo(ctx, User);
            Assert.False(flags[byVideo]);
            Assert.False(flags[byCollection]);
        }

        [Fact]
        public async Task Anonymous_request_owns_nothing()
        {
            using var ctx = NewContext();
            var coll = AddCollection(ctx);
            var direct = AddVideo(ctx);
            var viaCollection = AddVideo(ctx, coll);
            var repo = new EntitlementRepository(ctx);
            await repo.AddEntitlement(User, ContentTargetType.Video, direct, "price_x", "pi_x", DateTime.UtcNow.AddDays(-1));
            await repo.AddEntitlement(User, ContentTargetType.Collection, coll, "price_c", "pi_c", DateTime.UtcNow.AddDays(-1));

            // Someone else's entitlements never leak onto an anonymous (or another user's) listing.
            Assert.All((await OwnedByVideo(ctx, null)).Values, owned => Assert.False(owned));
            Assert.All((await OwnedByVideo(ctx, "  ")).Values, owned => Assert.False(owned));
            Assert.All((await OwnedByVideo(ctx, "someone-else")).Values, owned => Assert.False(owned));
        }

        [Fact]
        public async Task DelayedAccess_purchase_still_in_its_cooling_off_window_is_owned_but_not_playable()
        {
            using var ctx = NewContext();
            var coll = AddCollection(ctx);
            var direct = AddVideo(ctx);
            var viaCollection = AddVideo(ctx, coll);
            var repo = new EntitlementRepository(ctx);
            // AccessFromUtc in the FUTURE: bought, cooling-off window still open.
            var future = DateTime.UtcNow.AddDays(13);
            await repo.AddEntitlement(User, ContentTargetType.Video, direct, "price_x", "pi_x", future);
            await repo.AddEntitlement(User, ContentTargetType.Collection, coll, "price_c", "pi_c", future);

            var flags = await OwnedByVideo(ctx, User);
            // Owned (the buyer paid; the FE labels it "Purchased")...
            Assert.True(flags[direct]);
            Assert.True(flags[viaCollection]);
            // ...while the playback gate is unchanged and still refuses until the window closes.
            Assert.False(await repo.HasVideoEntitlement(User, direct));
            Assert.False(await repo.HasVideoEntitlement(User, viaCollection));
        }

        [Fact]
        public async Task Owned_is_case_insensitive_in_the_user_id_like_the_playback_gate()
        {
            using var ctx = NewContext();
            var video = AddVideo(ctx);
            await new EntitlementRepository(ctx)
                .AddEntitlement(User, ContentTargetType.Video, video, "price_x", "pi_x", DateTime.UtcNow.AddDays(-1));

            // The JWT `nameid` claim arrives UPPER-cased while the column holds the lowercase id — a
            // case-sensitive compare here would report the buyer's own purchase as not owned.
            Assert.True((await OwnedByVideo(ctx, User.ToUpperInvariant()))[video]);
        }

        [Fact]
        public async Task Featured_shelf_carries_the_same_flag_as_the_listing()
        {
            using var ctx = NewContext();
            var coll = AddCollection(ctx);
            var viaCollection = AddVideo(ctx, coll);
            var unowned = AddVideo(ctx);
            var featured = new FeaturedRepository(ctx);
            Assert.True(await featured.AddAsync(viaCollection));
            Assert.True(await featured.AddAsync(unowned));
            await new EntitlementRepository(ctx)
                .AddEntitlement(User, ContentTargetType.Collection, coll, "price_c", "pi_c", DateTime.UtcNow.AddDays(-1));

            // The shelf renders the same FilmTileDto, so it must agree with the listing — otherwise the
            // very same video shows "Purchased" in one row and a lock in the other.
            var svc = new FeaturedService(featured, new EntitlementRepository(ctx));
            var tiles = (await svc.GetOrderedAsync(User)).ToDictionary(t => t.Id, t => t.Owned);
            Assert.True(tiles[viaCollection]);
            Assert.False(tiles[unowned]);
            Assert.All((await svc.GetOrderedAsync(null)).Select(t => t.Owned), owned => Assert.False(owned));
        }
    }
}
