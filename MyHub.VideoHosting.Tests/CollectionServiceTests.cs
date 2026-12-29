using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The collection (course) management + pricing loop that has no coverage yet: CRUD, video
    /// assignment, and — the part where a bug means paid-no-access or a dead buy button — the one-time
    /// price path. Uses REAL CollectionRepository/ContentPriceRepository/EntitlementRepository over EF, a
    /// fake Stripe that persists the ContentPrice mapping exactly as the real service does, and a fake
    /// plan source. Proves a priced collection produces a Collection-targeted ContentPrice and that a
    /// granted collection entitlement then unlocks every assigned video (collection -> video resolution).
    /// </summary>
    public class CollectionServiceTests
    {
        private const string ProductId = "prod_test";

        private static AppDbContext NewContext()
        {
            // The reprice swap runs in a transaction; the in-memory provider has none, so let it pass through.
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            return new AppDbContext(options);
        }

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

        private static CollectionService Service(AppDbContext ctx, bool hasProduct = true) =>
            Service(ctx, new FakeStripe(ctx), new ContentPriceRepository(ctx), hasProduct);

        private static CollectionService Service(AppDbContext ctx, FakeStripe stripe, IContentPriceRepository prices, bool hasProduct = true)
        {
            var collections = new CollectionRepository(ctx);
            var plans = new FakePlans
            {
                Existing = hasProduct ? new SubscriptionPlanDto(ProductId, "Plan", "desc") : null
            };
            return new CollectionService(collections, prices, stripe, plans, NullLogger<CollectionService>.Instance);
        }

        private static List<DAL.DAOs.ContentPrice> ActivePrices(AppDbContext ctx, Guid collectionId) =>
            ctx.ContentPrices.AsNoTracking().Where(cp =>
                cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == collectionId).ToList();

        [Fact]
        public async Task Create_then_GetById_roundtrips_name_and_description()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var created = await svc.CreateAsync("Course A", "Two great videos");
            var details = await svc.GetByIdAsync(created.Id);
            Assert.NotNull(details);
            Assert.Equal("Course A", details!.Name);
            Assert.Equal("Two great videos", details.Description);
            Assert.Empty(details.Videos);
            Assert.False(details.HasOneTimePrice);
        }

        [Fact]
        public async Task Assign_and_unassign_set_and_clear_membership()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            var video = AddVideo(ctx);

            Assert.Equal(CollectionAssignOutcome.Ok, await svc.AssignVideoAsync(coll.Id, video));
            Assert.Equal(video, (await svc.GetByIdAsync(coll.Id))!.Videos.Single().Id);

            Assert.Equal(CollectionAssignOutcome.Ok, await svc.UnassignVideoAsync(coll.Id, video));
            Assert.Empty((await svc.GetByIdAsync(coll.Id))!.Videos);
        }

        [Fact]
        public async Task Assign_maps_missing_collection_and_missing_video_distinctly()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            var video = AddVideo(ctx);

            Assert.Equal(CollectionAssignOutcome.CollectionNotFound, await svc.AssignVideoAsync(Guid.NewGuid(), video));
            Assert.Equal(CollectionAssignOutcome.VideoNotFound, await svc.AssignVideoAsync(coll.Id, Guid.NewGuid()));
        }

        [Fact]
        public async Task Set_price_creates_a_collection_targeted_content_price()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");

            var outcome = await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });
            Assert.Equal(CollectionSetPriceOutcome.Ok, outcome);

            // GetActiveForTarget intentionally returns only the mapping identity (the controller enriches
            // amount/currency from Stripe), so assert TargetType/TargetId/Active here...
            var mapping = await new ContentPriceRepository(ctx).GetActiveForTarget(ContentTargetType.Collection, coll.Id);
            Assert.NotNull(mapping);
            Assert.Equal(ContentTargetType.Collection, mapping!.TargetType);
            Assert.Equal(coll.Id, mapping.TargetId);
            Assert.True(mapping.Active);

            // ...and the immutable amount/currency on the persisted row (what the tile join reads).
            var row = ctx.ContentPrices.Single(cp =>
                cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == coll.Id);
            Assert.Equal(4900, row.UnitAmount);
            Assert.Equal("pln", row.Currency);

            // And the collection now reports the price for the buy surface.
            var details = await svc.GetByIdAsync(coll.Id);
            Assert.True(details!.HasOneTimePrice);
            Assert.Equal(4900, details.OneTimePrice!.Amount);
        }

        [Fact]
        public async Task Set_price_on_missing_collection_is_NotFound()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var outcome = await svc.SetPriceAsync(Guid.NewGuid(), new OneTimePriceInfo { Amount = 1000, Currency = "pln" });
            Assert.Equal(CollectionSetPriceOutcome.NotFound, outcome);
        }

        [Fact]
        public async Task Set_price_without_valid_amount_is_PriceRequired()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            Assert.Equal(CollectionSetPriceOutcome.PriceRequired, await svc.SetPriceAsync(coll.Id, null!));
            Assert.Equal(CollectionSetPriceOutcome.PriceRequired, await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 0, Currency = "pln" }));
            Assert.Equal(CollectionSetPriceOutcome.PriceRequired, await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 1000, Currency = "" }));
        }

        [Fact]
        public async Task Set_price_without_a_subscription_product_is_PaymentsNotConfigured()
        {
            using var ctx = NewContext();
            var svc = Service(ctx, hasProduct: false);
            var coll = await svc.CreateAsync("C", "");
            Assert.Equal(CollectionSetPriceOutcome.PaymentsNotConfigured,
                await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 1000, Currency = "pln" }));
        }

        // KAN-69: a price below Stripe's per-currency minimum used to save cleanly here and only fail for
        // the BUYER at checkout ("total amount due must add up to at least 2.00 zl PLN"). It is now
        // refused at save time. The policy table itself is covered in StripeMinimumChargePolicyTests.
        [Fact]
        public async Task Set_price_below_the_stripe_minimum_is_refused_and_persists_nothing()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");

            // 1.50 zl — the shape of the original report. Distinct from PriceRequired: it is a well-formed
            // price, it is just one Stripe will never charge.
            var outcome = await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 150, Currency = "pln" });

            Assert.Equal(CollectionSetPriceOutcome.PriceBelowStripeMinimum, outcome);
            Assert.Null(await new ContentPriceRepository(ctx).GetActiveForTarget(ContentTargetType.Collection, coll.Id));
        }

        [Fact]
        public async Task Set_price_exactly_at_the_stripe_minimum_saves()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");

            // Exactly 2.00 zl — the boundary the ticket's manual fix ("reprice to >= 2 zl") landed on.
            Assert.Equal(CollectionSetPriceOutcome.Ok,
                await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 200, Currency = "pln" }));
            Assert.Equal(200, ctx.ContentPrices.Single(cp =>
                cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == coll.Id).UnitAmount);
        }

        [Fact]
        public async Task The_minimum_follows_the_prices_own_currency()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");

            // 1.50 is below PLN's 2.00 floor but well above GBP's 0.30. The check must follow the currency
            // ON THE PRICE — the only currency source this codebase has — not a hardcoded PLN.
            Assert.Equal(CollectionSetPriceOutcome.Ok,
                await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 150, Currency = "gbp" }));
        }

        [Fact]
        public async Task A_refused_reprice_leaves_the_existing_price_intact()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });

            // Validation runs before any Stripe call, so a refused reprice neither touches the current price nor
            // leaves an orphan Stripe price behind.
            Assert.Equal(CollectionSetPriceOutcome.PriceBelowStripeMinimum,
                await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 150, Currency = "pln" }));

            var active = ctx.ContentPrices.Single(cp =>
                cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == coll.Id);
            Assert.Equal(4900, active.UnitAmount); // still buyable, at the old price
        }

        [Fact]
        public async Task Repricing_leaves_exactly_one_active_price_with_the_new_amount()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");

            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 9900, Currency = "pln" });

            var active = ctx.ContentPrices.Where(cp =>
                cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == coll.Id).ToList();
            Assert.Single(active);
            Assert.Equal(9900, active[0].UnitAmount);
        }

        // KAN-187: the reprice used to deactivate the old price BEFORE creating the new one, so a failed
        // create left the collection with no price at all. It now creates first and retires the old one last.
        [Fact]
        public async Task A_failed_stripe_create_on_reprice_leaves_the_old_price_active()
        {
            using var ctx = NewContext();
            var stripe = new FakeStripe(ctx);
            var svc = Service(ctx, stripe, new ContentPriceRepository(ctx));
            var coll = await svc.CreateAsync("C", "");
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });
            var oldPriceId = ActivePrices(ctx, coll.Id).Single().StripePriceId;

            stripe.FailCreate = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 9900, Currency = "pln" }));

            var active = Assert.Single(ActivePrices(ctx, coll.Id));
            Assert.Equal(oldPriceId, active.StripePriceId);
            Assert.Equal(4900, active.UnitAmount);
            Assert.Empty(stripe.Archived); // the old Stripe price was not touched either
        }

        [Fact]
        public async Task A_failed_local_swap_on_reprice_keeps_the_old_price_and_archives_the_new_stripe_price()
        {
            using var ctx = NewContext();
            var stripe = new FakeStripe(ctx);
            var prices = new FailingSwapPrices(new ContentPriceRepository(ctx));
            var svc = Service(ctx, stripe, prices);
            var coll = await svc.CreateAsync("C", "");
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });
            var oldPriceId = ActivePrices(ctx, coll.Id).Single().StripePriceId;

            prices.FailSwap = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 9900, Currency = "pln" }));

            Assert.Equal(oldPriceId, Assert.Single(ActivePrices(ctx, coll.Id)).StripePriceId);
            // Compensation: the orphan Stripe price created for the failed reprice is archived, the old one is not.
            var orphan = Assert.Single(stripe.Archived);
            Assert.Equal(stripe.Created.Last(), orphan);
            Assert.NotEqual(oldPriceId, orphan);
        }

        [Fact]
        public async Task A_successful_reprice_leaves_one_active_price_and_archives_the_old_stripe_price()
        {
            using var ctx = NewContext();
            var stripe = new FakeStripe(ctx);
            var svc = Service(ctx, stripe, new ContentPriceRepository(ctx));
            var coll = await svc.CreateAsync("C", "");
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });
            var oldPriceId = ActivePrices(ctx, coll.Id).Single().StripePriceId;

            Assert.Equal(CollectionSetPriceOutcome.Ok,
                await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 9900, Currency = "pln" }));

            var active = Assert.Single(ActivePrices(ctx, coll.Id));
            Assert.Equal(9900, active.UnitAmount);
            Assert.Equal(stripe.Created.Last(), active.StripePriceId);
            Assert.Equal(new[] { oldPriceId }, stripe.Archived);
        }

        [Fact]
        public async Task Remove_price_deactivates_the_mapping()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });

            Assert.True(await svc.RemovePriceAsync(coll.Id));
            Assert.Null(await new ContentPriceRepository(ctx).GetActiveForTarget(ContentTargetType.Collection, coll.Id));
            // Missing collection -> false.
            Assert.False(await svc.RemovePriceAsync(Guid.NewGuid()));
        }

        [Fact]
        public async Task GetAll_reports_video_count_and_active_price()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            AddVideoTo(ctx, svc, coll.Id);
            AddVideoTo(ctx, svc, coll.Id);
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });

            var all = await svc.GetAllAsync();
            var dto = all.Single(c => c.Id == coll.Id);
            Assert.Equal(2, dto.VideoCount);
            Assert.True(dto.HasOneTimePrice);
            Assert.Equal(4900, dto.OneTimePrice!.Amount);
        }

        [Fact]
        public async Task Delete_deactivates_the_price_and_orphans_member_videos_to_default_grouping()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("C", "");
            var video = AddVideoTo(ctx, svc, coll.Id);
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });

            Assert.True(await svc.DeleteAsync(coll.Id));
            Assert.Null(await svc.GetByIdAsync(coll.Id));
            // Price no longer active anywhere for that collection id.
            Assert.Null(await new ContentPriceRepository(ctx).GetActiveForTarget(ContentTargetType.Collection, coll.Id));
            // Video survived, its membership cleared (in-memory provider doesn't cascade SetNull, so the
            // service leaves it to the FK on a real DB; here we just assert the video still exists).
            Assert.NotNull(await ctx.VideosMetadata.FindAsync(video));
        }

        [Fact]
        public async Task Priced_collection_entitlement_unlocks_every_assigned_video()
        {
            using var ctx = NewContext();
            var svc = Service(ctx);
            var coll = await svc.CreateAsync("Course", "");
            var v1 = AddVideoTo(ctx, svc, coll.Id);
            var v2 = AddVideoTo(ctx, svc, coll.Id);
            var vOutside = AddVideo(ctx); // not in the collection
            await svc.SetPriceAsync(coll.Id, new OneTimePriceInfo { Amount = 4900, Currency = "pln" });

            // Simulate the webhook grant: a completed purchase of the collection price grants a
            // Collection entitlement (TargetType/TargetId keyed off the ContentPrice mapping).
            const string user = "buyer-1";
            var ents = new EntitlementRepository(ctx);
            // accessFromUtc in the past = the cooling-off window has already closed, which is what this
            // test is about (collection fan-out, not the window itself — CoolingOffTests covers that).
            await ents.AddEntitlement(user, ContentTargetType.Collection, coll.Id, "price_x", "pi_x", DateTime.UtcNow.AddDays(-1));

            // Both assigned videos are now unlocked by the single collection entitlement...
            Assert.True(await ents.HasVideoEntitlement(user, v1));
            Assert.True(await ents.HasVideoEntitlement(user, v2));
            // ...a video outside the collection is not.
            Assert.False(await ents.HasVideoEntitlement(user, vOutside));
            // ...and a different user with no entitlement gets nothing.
            Assert.False(await ents.HasVideoEntitlement("someone-else", v1));
        }

        private static Guid AddVideoTo(AppDbContext ctx, CollectionService svc, Guid collectionId)
        {
            var id = AddVideo(ctx);
            svc.AssignVideoAsync(collectionId, id).GetAwaiter().GetResult();
            return id;
        }

        // Persists the ContentPrice mapping exactly as the real StripeProductsService.CreateOneTimeContentPrice
        // does (Active=true, target, amount, currency) so DeactivateForTarget / GetActiveForTarget behave for
        // real. Mirrors the real service's "at most one active per target" guard.
        // CreateOneTimeStripePrice (the reprice path) touches no DB, like the real one; FailCreate simulates a
        // Stripe error. Created/Archived record the Stripe-side calls.
        private sealed class FakeStripe : IStripeProductsService
        {
            private readonly AppDbContext _ctx;
            public FakeStripe(AppDbContext ctx) => _ctx = ctx;
            public bool FailCreate;
            public List<string> Created = new();
            public List<string> Archived = new();

            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId)
            {
                if (FailCreate) throw new InvalidOperationException("Stripe is unavailable");
                var priceId = "price_" + Guid.NewGuid().ToString("N");
                Created.Add(priceId);
                return Task.FromResult(new PriceDto(priceId, true, productId, currencyCode, unitAmount, string.Empty));
            }

            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId)
            {
                var existing = _ctx.ContentPrices.FirstOrDefault(cp => cp.Active && cp.TargetType == targetType && cp.TargetId == targetId);
                if (existing != null)
                    throw new InvalidOperationException("An active one-time price already exists for this target");
                var priceId = "price_" + Guid.NewGuid().ToString("N");
                _ctx.ContentPrices.Add(new DAL.DAOs.ContentPrice
                {
                    Id = Guid.NewGuid(),
                    StripePriceId = priceId,
                    TargetType = targetType,
                    TargetId = targetId,
                    Active = true,
                    UnitAmount = unitAmount,
                    Currency = currencyCode
                });
                _ctx.SaveChanges();
                return Task.FromResult(new PriceDto(priceId, true, productId, currencyCode, unitAmount, string.Empty));
            }

            public Task<PriceDto> TogglePriceState(string priceId)
            {
                Archived.Add(priceId);
                return Task.FromResult(new PriceDto(priceId, false, ProductId, "pln", 0, string.Empty));
            }

            public Task<SubscriptionPlanDto> UpsertStripeProduct(string n, string d) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
        }

        // The real repository, except the reprice swap can be made to fail (a DB error mid-reprice).
        private sealed class FailingSwapPrices : IContentPriceRepository
        {
            private readonly IContentPriceRepository _inner;
            public FailingSwapPrices(IContentPriceRepository inner) => _inner = inner;
            public bool FailSwap;

            public Task<List<string>> ReplaceActiveForTarget(ContentTargetType t, Guid id, string stripePriceId, long? amount, string currency) =>
                FailSwap ? throw new InvalidOperationException("database unavailable") : _inner.ReplaceActiveForTarget(t, id, stripePriceId, amount, currency);
            public Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType t, Guid id, long? amount, string currency) => _inner.AddContentPrice(stripePriceId, t, id, amount, currency);
            public Task<List<string>> DeactivateForTarget(ContentTargetType t, Guid id) => _inner.DeactivateForTarget(t, id);
            public Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId) => _inner.GetActiveByStripePriceId(stripePriceId);
            public Task<bool> DeactivateByStripePriceId(string stripePriceId) => _inner.DeactivateByStripePriceId(stripePriceId);
            public Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType t, Guid id) => _inner.GetActiveForTarget(t, id);
        }

        private sealed class FakePlans : ISubscriptionPlanService
        {
            public SubscriptionPlanDto? Existing;
            public Task<bool> HasAnyProduct() => Task.FromResult(Existing != null);
            public Task<SubscriptionPlanDto> FetchSubscriptionPlan() => Task.FromResult(Existing!);
            public Task<int> DeleteSubscriptionPlan(string id) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> FetchSubscriptionPlanById(string id) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpdateSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> SaveSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
        }
    }
}
