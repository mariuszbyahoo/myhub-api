using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Services;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    // Test backfill (batch 3): PromoEligibility called directly (AboutPromoServiceTests reach it through the services).
    public class PromoEligibilityTests
    {
        private static readonly Guid VideoId = Guid.Parse("12345678-1234-1234-1234-123456789abc");

        private static (PromoEligibility Sut, Recorder<IContentPriceRepository> Prices, Recorder<IAboutPromoRepository> Promo) Sut(
            ContentPriceInfo? activePrice = null, bool isPromo = false, VideoFormat? format = null)
        {
            var prices = Recorder<IContentPriceRepository>.Create();
            prices.Returns["GetActiveForTarget"] = Task.FromResult(activePrice);
            var promo = Recorder<IAboutPromoRepository>.Create();
            promo.Returns["IsPromoAsync"] = Task.FromResult(isPromo);
            promo.Returns["GetVideoFormatAsync"] = Task.FromResult(format);
            return (new PromoEligibility(prices.Proxy, promo.Proxy), prices, promo);
        }

        // ---------------- HasActiveOneTimePriceAsync ----------------

        [Fact]
        public async Task HasActiveOneTimePrice_is_true_for_a_video_with_an_active_price()
            => Assert.True(await Sut(activePrice: new ContentPriceInfo { Active = true }).Sut.HasActiveOneTimePriceAsync(VideoId));

        [Fact]
        public async Task HasActiveOneTimePrice_is_false_without_one()
            => Assert.False(await Sut().Sut.HasActiveOneTimePriceAsync(VideoId));

        [Fact]
        public async Task HasActiveOneTimePrice_asks_for_the_video_target_not_a_collection()
        {
            var (sut, prices, _) = Sut();

            await sut.HasActiveOneTimePriceAsync(VideoId);

            Assert.Equal(new object?[] { ContentTargetType.Video, VideoId }, Assert.Single(prices.Calls).Args);
        }

        [Fact]
        public async Task HasActiveOneTimePrice_of_the_empty_guid_is_asked_like_any_other()
        {
            var (sut, prices, _) = Sut();

            Assert.False(await sut.HasActiveOneTimePriceAsync(Guid.Empty));
            Assert.Equal(Guid.Empty, Assert.Single(prices.Calls).Args[1]);
        }

        // ---------------- IsPromoAsync ----------------

        [Fact]
        public async Task IsPromo_is_true_for_a_promo_film()
            => Assert.True(await Sut(isPromo: true).Sut.IsPromoAsync(VideoId));

        [Fact]
        public async Task IsPromo_is_false_for_a_film_that_is_not_promo()
            => Assert.False(await Sut(isPromo: false).Sut.IsPromoAsync(VideoId));

        [Fact]
        public async Task IsPromo_asks_about_the_given_video_and_nothing_else()
        {
            var (sut, prices, promo) = Sut();

            await sut.IsPromoAsync(VideoId);

            Assert.Equal(VideoId, Assert.Single(promo.Calls).Args[0]);
            Assert.Empty(prices.Calls);
        }

        [Fact]
        public async Task IsPromo_does_not_depend_on_the_price()
            => Assert.True(await Sut(activePrice: new ContentPriceInfo { Active = true }, isPromo: true).Sut.IsPromoAsync(VideoId));

        // ---------------- IsFormatPromoIneligibleAsync ----------------

        [Fact]
        public async Task IsFormatPromoIneligible_is_true_for_a_vr_film()
            => Assert.True(await Sut(format: VideoFormat.VR).Sut.IsFormatPromoIneligibleAsync(VideoId));

        [Fact]
        public async Task IsFormatPromoIneligible_is_false_for_a_2d_film()
            => Assert.False(await Sut(format: VideoFormat.TwoD).Sut.IsFormatPromoIneligibleAsync(VideoId));

        [Fact]
        public async Task IsFormatPromoIneligible_is_false_for_a_film_whose_format_is_unknown()
            => Assert.False(await Sut(format: null).Sut.IsFormatPromoIneligibleAsync(VideoId));

        [Fact]
        public async Task IsFormatPromoIneligible_asks_about_the_given_video()
        {
            var (sut, _, promo) = Sut(format: VideoFormat.VR);

            await sut.IsFormatPromoIneligibleAsync(VideoId);

            Assert.Equal(VideoId, Assert.Single(promo.Calls).Args[0]);
        }
    }
}
