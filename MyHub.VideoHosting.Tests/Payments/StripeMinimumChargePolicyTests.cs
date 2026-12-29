using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // KAN-69. The reported "collection buy 400" was Stripe refusing a sub-minimum charge at CHECKOUT —
    // the price had saved cleanly, so the only person who ever met the error was the buyer. This covers
    // the policy table that moves that refusal to SAVE time, plus the video access path that uses it.
    // (The collection path's service-level tests live with the other pricing tests in
    // CollectionServiceTests, which already owns the fake Stripe/plan seams.)
    public class StripeMinimumChargePolicyTests
    {
        // ── The policy table ─────────────────────────────────────────────────────────────────────────

        [Theory]
        // The exact case from the ticket: 1.50 zl < Stripe's 2.00 PLN floor.
        [InlineData(150, "pln", true)]
        [InlineData(199, "pln", true)]
        [InlineData(200, "pln", false)]  // AT the minimum is allowed — the doc says "at least"
        [InlineData(4900, "pln", false)]
        // A second currency with a DIFFERENT floor, so a single hardcoded number can't pass this file.
        [InlineData(29, "gbp", true)]
        [InlineData(30, "gbp", false)]   // GBP's floor is 0.30, lower than PLN's 2.00...
        [InlineData(150, "gbp", false)]  // ...so the very amount that fails in PLN is fine in GBP
        // And a third and fourth, pinning USD/EUR at 0.50.
        [InlineData(49, "usd", true)]
        [InlineData(50, "usd", false)]
        [InlineData(49, "eur", true)]
        [InlineData(50, "eur", false)]
        public void Minimum_is_per_currency(long amount, string currency, bool below)
        {
            Assert.Equal(below, StripeMinimumChargePolicy.IsBelowMinimum(amount, currency));
        }

        [Fact]
        public void Currency_matching_is_case_insensitive()
        {
            // Stripe wants lowercase, but the admin form is free text and the DB column stores whatever
            // arrived. A stray "PLN" must not silently skip the check.
            Assert.True(StripeMinimumChargePolicy.IsBelowMinimum(150, "PLN"));
            Assert.True(StripeMinimumChargePolicy.IsBelowMinimum(150, "Pln"));
            Assert.True(StripeMinimumChargePolicy.IsBelowMinimum(150, " pln "));
        }

        [Fact]
        public void Zero_decimal_currencies_are_compared_in_minor_units()
        {
            // JPY has no minor unit, so the doc's "50 JPY" IS 50 in the API — not 5000. Getting this
            // backwards would reject every legitimate yen price under 50.00.
            Assert.True(StripeMinimumChargePolicy.IsBelowMinimum(49, "jpy"));
            Assert.False(StripeMinimumChargePolicy.IsBelowMinimum(50, "jpy"));
            // MXN is written "10 MXN" but IS two-decimal, so the floor is 1000 centavos.
            Assert.True(StripeMinimumChargePolicy.IsBelowMinimum(999, "mxn"));
            Assert.False(StripeMinimumChargePolicy.IsBelowMinimum(1000, "mxn"));
        }

        [Theory]
        [InlineData("xyz")]  // not a real currency
        [InlineData("isk")]  // real, but absent from Stripe's minimum table
        [InlineData("")]
        [InlineData(null)]
        public void An_unknown_currency_fails_open(string? currency)
        {
            // Deliberate: this is hardening for a known failure, not a currency allow-list. A stale table
            // blocking a legitimate save would be a worse regression than the bug being fixed, and Stripe
            // still enforces its own floor at checkout for anything we don't know about.
            Assert.False(StripeMinimumChargePolicy.IsBelowMinimum(1, currency));
            Assert.Null(StripeMinimumChargePolicy.MinimumFor(currency));
        }

        [Fact]
        public void The_message_names_the_applicable_minimum_and_currency()
        {
            // The code is what the SPA branches on; the message is what tells the admin what to type.
            var msg = StripeMinimumChargePolicy.DescribeMinimum("pln");
            Assert.Contains("2.00 PLN", msg);
            Assert.Equal("price-below-stripe-minimum", StripeMinimumChargePolicy.BelowMinimumCode);
        }

        // ── The video access write path ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task Vod_video_priced_below_the_minimum_is_refused_before_payments_are_consulted()
        {
            using var ctx = NewContext();
            var videoId = AddVideo(ctx);

            // The plan service and Stripe are null! on purpose: the guard must return BEFORE either is
            // touched, so a bad amount is refused identically whether or not payments are configured.
            // A leak would NRE and fail this test rather than silently reorder the checks. (Same trick as
            // AboutPromoServiceTests.Pricing_a_currently_promo_film_is_rejected.)
            var access = new AccessService(new FilmsRepository(ctx), new ContentPriceRepository(ctx), null!, null!,
                new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

            var outcome = await access.SetAccessAsync(videoId, AccessState.Vod,
                new OneTimePriceInfo { Amount = 150, Currency = "pln" });

            // Distinct from PriceRequired: 1.50 zl is a well-formed price, it is just unsellable.
            Assert.Equal(AccessSetOutcome.PriceBelowStripeMinimum, outcome);
            Assert.Null(await new ContentPriceRepository(ctx).GetActiveForTarget(ContentTargetType.Video, videoId));
        }

        [Fact]
        public async Task A_priceless_state_is_unaffected_by_the_minimum_check()
        {
            using var ctx = NewContext();
            var videoId = AddVideo(ctx);
            var access = new AccessService(new FilmsRepository(ctx), new ContentPriceRepository(ctx), null!, null!,
                new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

            // Free/Subscribe carry no price at all; the new guard must not resurrect the old regression
            // where a priceless save 400ed (see FilmsAccessEndpointTests).
            Assert.Equal(AccessSetOutcome.Ok, await access.SetAccessAsync(videoId, AccessState.Free, null!));
            Assert.Equal(AccessSetOutcome.Ok, await access.SetAccessAsync(videoId, AccessState.Subscribe, null!));
        }

        // ── Fixtures ─────────────────────────────────────────────────────────────────────────────────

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
