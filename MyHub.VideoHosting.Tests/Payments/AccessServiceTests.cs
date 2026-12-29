using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Services;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Test backfill (batch 3): AccessService.SetAccessAsync branches not covered by the EF-backed tests
    // (FreeForRegisteredAccessServiceTests, StripeMinimumChargePolicyTests, AboutPromoServiceTests).
    public class AccessServiceTests
    {
        private static readonly Guid VideoId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        private sealed class Harness
        {
            public Recorder<IFilmsRepository> Films { get; } = Recorder<IFilmsRepository>.Create();
            public Recorder<IContentPriceRepository> Prices { get; } = Recorder<IContentPriceRepository>.Create();
            public Recorder<IStripeProductsService> Stripe { get; } = Recorder<IStripeProductsService>.Create();
            public Recorder<ISubscriptionPlanService> Plans { get; } = Recorder<ISubscriptionPlanService>.Create();
            public Recorder<IPromoEligibility> Promo { get; } = Recorder<IPromoEligibility>.Create();

            public Harness(bool exists = true, bool hasActivePrice = false, string? productId = "prod_1")
            {
                if (exists)
                    Films.Returns["GetVideoMetadata"] = Task.FromResult(new VideoMetadataDto(VideoId, "v", "d", "00:00:05", "t.jpg", "", DateTimeOffset.UtcNow)
                    { HasOneTimePrice = hasActivePrice });
                Films.Returns["SetAccessFlags"] = Task.FromResult(true);
                Plans.Returns["FetchSubscriptionPlan"] = Task.FromResult(productId == null ? null! : new SubscriptionPlanDto(productId, "Plan", "d"));
                Prices.Returns["DeactivateForTarget"] = Task.FromResult(new List<string>());
            }

            public AccessService Service() => new(Films.Proxy, Prices.Proxy, Stripe.Proxy, Plans.Proxy, Promo.Proxy);

            public object?[]? Flags() => Films.Calls.SingleOrDefault(c => c.Method.Name == "SetAccessFlags")?.Args;
            public IEnumerable<Recorder<IStripeProductsService>.Call> StripeCalls(string name) => Stripe.Calls.Where(c => c.Method.Name == name);
        }

        private static OneTimePriceInfo Price(long amount = 4900, string currency = "pln") => new() { Amount = amount, Currency = currency };

        [Fact]
        public async Task SubscribeOrVod_without_a_price_creates_one_on_the_plan_product_and_keeps_it_in_the_subscription()
        {
            var h = new Harness();

            Assert.Equal(AccessSetOutcome.Ok, await h.Service().SetAccessAsync(VideoId, AccessState.SubscribeOrVod, Price()));

            var create = Assert.Single(h.StripeCalls("CreateOneTimeContentPrice"));
            Assert.Equal(new object?[] { "prod_1", "pln", 4900, ContentTargetType.Video, VideoId }, create.Args);
            Assert.Equal(new object?[] { VideoId, false, true, null }, h.Flags());
        }

        [Fact]
        public async Task An_unknown_video_is_not_found_and_nothing_is_written()
        {
            var h = new Harness(exists: false);

            Assert.Equal(AccessSetOutcome.NotFound, await h.Service().SetAccessAsync(VideoId, AccessState.Free, null!));

            Assert.Null(h.Flags());
            Assert.Empty(h.Stripe.Calls);
        }

        [Fact]
        public async Task Vod_without_a_subscription_product_is_price_required_and_nothing_is_written()
        {
            var h = new Harness(productId: null);

            Assert.Equal(AccessSetOutcome.PriceRequired, await h.Service().SetAccessAsync(VideoId, AccessState.Vod, Price()));

            Assert.Empty(h.Stripe.Calls);
            Assert.Null(h.Flags());
        }

        [Theory]
        [InlineData(0, "pln")]
        [InlineData(4900, "  ")]
        public async Task Vod_with_a_zero_amount_or_a_blank_currency_is_price_required(long amount, string currency)
        {
            var h = new Harness();

            Assert.Equal(AccessSetOutcome.PriceRequired, await h.Service().SetAccessAsync(VideoId, AccessState.Vod, Price(amount, currency)));

            Assert.Empty(h.Stripe.Calls);
        }

        [Fact]
        public async Task Vod_on_a_film_that_already_has_an_active_price_needs_no_price_and_creates_none()
        {
            var h = new Harness(hasActivePrice: true);

            Assert.Equal(AccessSetOutcome.Ok, await h.Service().SetAccessAsync(VideoId, AccessState.Vod, null!));

            Assert.Empty(h.Stripe.Calls);
            Assert.Empty(h.Prices.Calls);
            Assert.Equal(new object?[] { VideoId, false, false, null }, h.Flags());
        }

        [Fact]
        public async Task Leaving_vod_deactivates_the_price_and_survives_a_stripe_failure()
        {
            var h = new Harness(hasActivePrice: true);
            h.Prices.Returns["DeactivateForTarget"] = Task.FromResult(new List<string> { "price_a", "price_b" });
            h.Stripe.Returns["TogglePriceState"] = Task.FromException<PriceDto>(new InvalidOperationException("stripe down"));

            Assert.Equal(AccessSetOutcome.Ok, await h.Service().SetAccessAsync(VideoId, AccessState.Subscribe, null!, freeForRegistered: true));

            Assert.Equal(new[] { "price_a", "price_b" }, h.StripeCalls("TogglePriceState").Select(c => (string)c.Args[0]!));
            Assert.Equal(new object?[] { VideoId, false, true, true }, h.Flags());
        }
    }
}
