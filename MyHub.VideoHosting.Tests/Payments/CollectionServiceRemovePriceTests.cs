using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Test backfill (batch 3): CollectionService.RemovePriceAsync, one behaviour per test (the EF-backed
    // CollectionServiceTests.Remove_price_deactivates_the_mapping covers the round trip).
    public class CollectionServiceRemovePriceTests
    {
        private static readonly Guid CollectionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        private sealed class Harness
        {
            public Recorder<ICollectionRepository> Collections { get; } = Recorder<ICollectionRepository>.Create();
            public Recorder<IContentPriceRepository> Prices { get; } = Recorder<IContentPriceRepository>.Create();
            public Recorder<IStripeProductsService> Stripe { get; } = Recorder<IStripeProductsService>.Create();

            public Harness(bool exists, params string[] activeStripePrices)
            {
                Collections.Returns["Exists"] = Task.FromResult(exists);
                Prices.Returns["DeactivateForTarget"] = Task.FromResult(activeStripePrices.ToList());
            }

            public CollectionService Service() => new(Collections.Proxy, Prices.Proxy, Stripe.Proxy,
                Recorder<ISubscriptionPlanService>.Create().Proxy, NullLogger<CollectionService>.Instance);
        }

        [Fact]
        public async Task RemovePrice_deactivates_the_collection_mapping_and_archives_its_stripe_price()
        {
            var h = new Harness(exists: true, "price_1");

            Assert.True(await h.Service().RemovePriceAsync(CollectionId));

            Assert.Equal(new object?[] { ContentTargetType.Collection, CollectionId }, Assert.Single(h.Prices.Calls).Args);
            Assert.Equal("price_1", Assert.Single(h.Stripe.Calls).Args[0]);
        }

        [Fact]
        public async Task RemovePrice_of_a_missing_collection_is_false_and_touches_no_price()
        {
            var h = new Harness(exists: false, "price_1");

            Assert.False(await h.Service().RemovePriceAsync(CollectionId));

            Assert.Empty(h.Prices.Calls);
            Assert.Empty(h.Stripe.Calls);
        }

        [Fact]
        public async Task RemovePrice_of_an_unpriced_collection_is_true_and_calls_stripe_for_nothing()
        {
            var h = new Harness(exists: true);

            Assert.True(await h.Service().RemovePriceAsync(CollectionId));

            Assert.Empty(h.Stripe.Calls);
        }

        [Fact]
        public async Task RemovePrice_is_still_true_when_stripe_cannot_archive_and_tries_every_price()
        {
            var h = new Harness(exists: true, "price_1", "price_2");
            h.Stripe.Returns["TogglePriceState"] = Task.FromException<PriceDto>(new InvalidOperationException("stripe down"));

            Assert.True(await h.Service().RemovePriceAsync(CollectionId));

            Assert.Equal(new[] { "price_1", "price_2" }, h.Stripe.Calls.Select(c => (string)c.Args[0]!));
        }
    }
}
