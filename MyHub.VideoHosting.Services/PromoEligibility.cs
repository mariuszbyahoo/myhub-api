using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>The single implementation of the promo ↔ pricing invariant (see
    /// <see cref="IPromoEligibility"/>). Reads the two authoritative facts from their repositories; the
    /// rule itself lives only here.</summary>
    public class PromoEligibility : IPromoEligibility
    {
        private readonly IContentPriceRepository _prices;
        private readonly IAboutPromoRepository _promo;

        public PromoEligibility(IContentPriceRepository prices, IAboutPromoRepository promo)
        {
            _prices = prices;
            _promo = promo;
        }

        public async Task<bool> HasActiveOneTimePriceAsync(Guid videoId) =>
            await _prices.GetActiveForTarget(ContentTargetType.Video, videoId) != null;

        public Task<bool> IsPromoAsync(Guid videoId) => _promo.IsPromoAsync(videoId);

        public async Task<bool> IsFormatPromoIneligibleAsync(Guid videoId) =>
            await _promo.GetVideoFormatAsync(videoId) == VideoFormat.VR;
    }
}
