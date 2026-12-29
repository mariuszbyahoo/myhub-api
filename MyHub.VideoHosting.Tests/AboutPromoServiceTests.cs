using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // Service/repo-level coverage of the /about promo mutation logic over EF InMemory. The seam absent on
    // this branch is the faked-Postgres integration host (WebApplicationFactory/Testcontainers) — so these
    // are service-level, exercising the REAL AboutPromoService + AboutPromoRepository + the library
    // anti-join. DB-only invariants (the UNIQUE index + FK cascade) are enforced by the migration/schema
    // and can't be exercised on InMemory; noted in the report.
    public class AboutPromoServiceTests
    {
        private static readonly Guid V1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
        private static readonly Guid V2 = Guid.Parse("11111111-0000-0000-0000-000000000002");
        private static readonly Guid V3 = Guid.Parse("11111111-0000-0000-0000-000000000003");

        private static AppDbContext NewCtx()
        {
            var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            foreach (var id in new[] { V1, V2, V3 })
                ctx.VideosMetadata.Add(new VideoMetadata
                {
                    Id = id, Name = "v" + id, Description = "", Length = "", ThumbnailName = id + ".jpg",
                    BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow,
                    HlsMasterPlaylistPath = $"videos/{id}/master.m3u8",
                });
            ctx.SaveChanges();
            return ctx;
        }

        private static AboutPromoService Svc(AppDbContext ctx) =>
            new(new AboutPromoRepository(ctx), new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

        [Fact]
        public async Task Mark_appends_at_end_and_is_idempotent()
        {
            using var ctx = NewCtx();
            var svc = Svc(ctx);
            Assert.Equal(PromoSetOutcome.Ok, await svc.SetPromoAsync(V1, true));
            Assert.Equal(PromoSetOutcome.Ok, await svc.SetPromoAsync(V2, true));
            Assert.Equal(PromoSetOutcome.Ok, await svc.SetPromoAsync(V1, true)); // idempotent, no duplicate

            var rows = ctx.AboutPromoVideos.OrderBy(a => a.Position).ToList();
            Assert.Equal(new[] { V1, V2 }, rows.Select(r => r.VideosMetadataId));
            Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.Position));
        }

        [Fact]
        public async Task Marking_a_nonexistent_video_returns_false()
        {
            using var ctx = NewCtx();
            Assert.Equal(PromoSetOutcome.NotFound, await Svc(ctx).SetPromoAsync(Guid.NewGuid(), true));
            Assert.Empty(ctx.AboutPromoVideos);
        }

        [Fact]
        public async Task Unmark_removes_and_closes_the_position_gap()
        {
            using var ctx = NewCtx();
            var svc = Svc(ctx);
            await svc.SetPromoAsync(V1, true); // 0
            await svc.SetPromoAsync(V2, true); // 1
            await svc.SetPromoAsync(V3, true); // 2

            Assert.Equal(PromoSetOutcome.Ok, await svc.SetPromoAsync(V2, false)); // remove the middle

            var rows = ctx.AboutPromoVideos.OrderBy(a => a.Position).ToList();
            Assert.Equal(new[] { V1, V3 }, rows.Select(r => r.VideosMetadataId));
            Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.Position)); // gap closed, contiguous
        }

        [Fact]
        public async Task Reorder_rewrites_contiguous_positions()
        {
            using var ctx = NewCtx();
            var svc = Svc(ctx);
            await svc.SetPromoAsync(V1, true);
            await svc.SetPromoAsync(V2, true);
            await svc.SetPromoAsync(V3, true);

            Assert.True(await svc.ReorderAsync(new[] { V3, V1, V2 }));

            var rows = ctx.AboutPromoVideos.OrderBy(a => a.Position).ToList();
            Assert.Equal(new[] { V3, V1, V2 }, rows.Select(r => r.VideosMetadataId));
            Assert.Equal(new[] { 0, 1, 2 }, rows.Select(r => r.Position));
        }

        [Fact]
        public async Task Reorder_rejects_a_set_that_is_not_exactly_the_promo_set()
        {
            using var ctx = NewCtx();
            var svc = Svc(ctx);
            await svc.SetPromoAsync(V1, true);
            await svc.SetPromoAsync(V2, true);

            Assert.False(await svc.ReorderAsync(new[] { V1, V3 }));       // V3 is not promo
            Assert.False(await svc.ReorderAsync(new[] { V1 }));           // missing V2
            Assert.False(await svc.ReorderAsync(new[] { V1, V2, V1 }));   // duplicate
            // The order is untouched after a rejected reorder.
            Assert.Equal(new[] { V1, V2 }, ctx.AboutPromoVideos.OrderBy(a => a.Position).Select(a => a.VideosMetadataId));
        }

        [Fact]
        public async Task Promo_films_are_hidden_from_the_library_listing()
        {
            using var ctx = NewCtx();
            await Svc(ctx).SetPromoAsync(V2, true);

            var page = await new FilmsRepository(ctx).GetFilmsPaginatedResult("", 1, 10);
            var ids = page.Films.Select(f => f.Id).ToList();

            Assert.Contains(V1, ids);
            Assert.Contains(V3, ids);
            Assert.DoesNotContain(V2, ids); // the promo film left the library listing
        }

        [Fact]
        public async Task Marketing_listing_returns_ONLY_promo_films_the_inverse_of_the_library()
        {
            // Backs the admin-only "Marketing" row: marketingOnly=true returns exactly the AboutPromoVideos
            // set — the inverse of the default library listing above.
            using var ctx = NewCtx();
            await Svc(ctx).SetPromoAsync(V2, true);

            var marketing = await new FilmsRepository(ctx).GetFilmsPaginatedResult("", 1, 10, marketingOnly: true);
            var ids = marketing.Films.Select(f => f.Id).ToList();

            Assert.Contains(V2, ids);         // the promo film IS in the marketing set
            Assert.DoesNotContain(V1, ids);   // non-promo films are excluded
            Assert.DoesNotContain(V3, ids);
            Assert.Single(ids);
        }

        [Fact]
        public async Task GetOrdered_returns_carousel_order_with_player_fields()
        {
            using var ctx = NewCtx();
            var svc = Svc(ctx);
            await svc.SetPromoAsync(V1, true);
            await svc.SetPromoAsync(V2, true);
            await svc.ReorderAsync(new[] { V2, V1 });

            var ordered = await svc.GetOrderedAsync();
            Assert.Equal(new[] { V2, V1 }, ordered.Select(p => p.MetadataId));
            Assert.Equal($"videos/{V2}/master.m3u8", ordered[0].HlsMasterPlaylistPath);
            Assert.Equal($"{V2}.jpg", ordered[0].ThumbnailName);
        }

        // ── Invariant: a film with an active one-time price is NOT eligible to be promo (enforced both ways) ──

        [Fact]
        public async Task Mark_rejects_a_film_with_an_active_one_time_price()
        {
            using var ctx = NewCtx();
            ctx.ContentPrices.Add(new ContentPrice
            {
                Id = Guid.NewGuid(), StripePriceId = "price_x", TargetType = ContentTargetType.Video,
                TargetId = V1, Active = true, UnitAmount = 1500, Currency = "pln",
            });
            await ctx.SaveChangesAsync();

            Assert.Equal(PromoSetOutcome.PriceConflict, await Svc(ctx).SetPromoAsync(V1, true));
            Assert.Empty(ctx.AboutPromoVideos); // not marked — loud reject, not a silent no-op
        }

        // ── Invariant: a VR film can't inline-play in the carousel, so it is NOT promo-eligible ────────────

        private static Guid AddVrFilm(AppDbContext ctx)
        {
            var id = Guid.NewGuid();
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = "vr", Description = "", Length = "", ThumbnailName = id + ".jpg",
                BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow, VideoFormat = VideoFormat.VR,
                HlsMasterPlaylistPath = $"videos/{id}/master.m3u8",
            });
            ctx.SaveChanges();
            return id;
        }

        [Fact]
        public async Task Mark_rejects_a_VR_film()
        {
            using var ctx = NewCtx();
            var vr = AddVrFilm(ctx);

            Assert.Equal(PromoSetOutcome.FormatNotEligible, await Svc(ctx).SetPromoAsync(vr, true));
            Assert.Empty(ctx.AboutPromoVideos); // VR can't inline-play — loud reject, never marked
        }

        [Fact]
        public async Task RemoveVrPromos_unmarks_VR_but_keeps_2D_and_closes_the_gap()
        {
            using var ctx = NewCtx();
            var vr = AddVrFilm(ctx);
            await Svc(ctx).SetPromoAsync(V1, true);              // 2D promo at position 0
            // A VR row can only exist as a legacy bad state (the mutator now blocks it) — insert directly.
            ctx.AboutPromoVideos.Add(new AboutPromoVideo { Id = Guid.NewGuid(), VideosMetadataId = vr, Position = 1 });
            await ctx.SaveChangesAsync();

            var removed = await new AboutPromoRepository(ctx).RemoveVrPromosAsync();

            Assert.Equal(1, removed);
            var rows = ctx.AboutPromoVideos.OrderBy(a => a.Position).ToList();
            Assert.Equal(new[] { V1 }, rows.Select(r => r.VideosMetadataId)); // VR gone, 2D kept
            Assert.Equal(new[] { 0 }, rows.Select(r => r.Position));          // contiguous
            Assert.Equal(0, await new AboutPromoRepository(ctx).RemoveVrPromosAsync()); // idempotent
        }

        [Fact]
        public async Task Pricing_a_currently_promo_film_is_rejected()
        {
            using var ctx = NewCtx();
            await Svc(ctx).SetPromoAsync(V1, true); // V1 is promo (and therefore priceless)

            // The promo guard returns BEFORE any Stripe/plan interaction, so those services are never
            // reached — passing null! proves the short-circuit (a leak would NRE and fail the test).
            var access = new AccessService(new FilmsRepository(ctx), new ContentPriceRepository(ctx), null!, null!,
                new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

            var outcome = await access.SetAccessAsync(V1, AccessState.Vod,
                new OneTimePriceInfo { Amount = 1500, Currency = "pln" });

            Assert.Equal(AccessSetOutcome.PromoConflict, outcome); // 409, not a silent unmark
        }

        [Fact]
        public async Task Marking_promo_atomically_removes_the_film_from_Featured()
        {
            using var ctx = NewCtx();
            ctx.FeaturedVideos.Add(new FeaturedVideo { Id = Guid.NewGuid(), VideoMetadataId = V1, Position = 0 });
            await ctx.SaveChangesAsync();

            Assert.Equal(PromoSetOutcome.Ok, await Svc(ctx).SetPromoAsync(V1, true));

            Assert.False(ctx.FeaturedVideos.Any(f => f.VideoMetadataId == V1)); // removed in the same txn
            Assert.True(ctx.AboutPromoVideos.Any(a => a.VideosMetadataId == V1)); // now promo
        }

        [Fact]
        public async Task Detail_DTO_carries_isAboutPromo()
        {
            using var ctx = NewCtx();
            var repo = new FilmsRepository(ctx);

            Assert.False((await repo.GetVideoMetadata(V1)).IsAboutPromo);
            await Svc(ctx).SetPromoAsync(V1, true);
            Assert.True((await repo.GetVideoMetadata(V1)).IsAboutPromo);
        }
    }
}
