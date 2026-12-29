using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>The sole mutator of a video's access shape. Maps a target AccessState to the row flags and
    /// the price, and applies them: create the one-time price when moving into a Vod state that lacks one,
    /// deactivate it (local + Stripe) when leaving Vod. The invalid state is unrepresentable (no enum
    /// value), so the invariant holds by SHAPE — no guard to remember.</summary>
    public class AccessService : IAccessService
    {
        private readonly IFilmsRepository _films;
        private readonly IContentPriceRepository _prices;
        private readonly IStripeProductsService _stripe;
        private readonly ISubscriptionPlanService _plans;
        private readonly IPromoEligibility _eligibility;

        public AccessService(IFilmsRepository films, IContentPriceRepository prices, IStripeProductsService stripe, ISubscriptionPlanService plans, IPromoEligibility eligibility)
        {
            _films = films;
            _prices = prices;
            _stripe = stripe;
            _plans = plans;
            _eligibility = eligibility;
        }

        public async Task<AccessSetOutcome> SetAccessAsync(Guid videoId, AccessState state, OneTimePriceInfo oneTimePrice, bool? freeForRegistered = null)
        {
            var video = await _films.GetVideoMetadata(videoId);
            if (video == null) return AccessSetOutcome.NotFound;

            // State -> the three facts. (The invalid combination has no enum value.)
            bool isPublic = state == AccessState.Free;
            bool includedInSub = state == AccessState.Subscribe || state == AccessState.SubscribeOrVod;
            bool needsPrice = state == AccessState.Vod || state == AccessState.SubscribeOrVod;

            bool hasActivePrice = video.HasOneTimePrice;

            // Invariant (shared predicate, other side): a promo film may NOT be given a one-time price.
            // Moving into a priced state (Vod/SubscribeOrVod) on a currently-promo film is a 409 — do NOT
            // silently unmark it. The admin must unmark it first.
            if (needsPrice && await _eligibility.IsPromoAsync(videoId))
                return AccessSetOutcome.PromoConflict;

            if (needsPrice && !hasActivePrice)
            {
                if (oneTimePrice == null || oneTimePrice.Amount <= 0 || string.IsNullOrWhiteSpace(oneTimePrice.Currency))
                    return AccessSetOutcome.PriceRequired;
                // Refuse a sub-minimum amount HERE rather than letting Stripe create the price and 400 the
                // first buyer. Checked before the product lookup so the answer doesn't depend on payments
                // config: a bad amount is a bad amount either way.
                if (StripeMinimumChargePolicy.IsBelowMinimum(oneTimePrice.Amount, oneTimePrice.Currency))
                    return AccessSetOutcome.PriceBelowStripeMinimum;
                var plan = await _plans.FetchSubscriptionPlan();
                var productId = plan?.Id;
                if (string.IsNullOrWhiteSpace(productId)) return AccessSetOutcome.PriceRequired; // no product to hang it on
                // Creates the Stripe price + the ContentPrice mapping (with amount+currency).
                await _stripe.CreateOneTimeContentPrice(productId, oneTimePrice.Currency, (int)oneTimePrice.Amount, ContentTargetType.Video, videoId);
            }
            else if (!needsPrice && hasActivePrice)
            {
                // Leaving Vod: deactivate the local mapping (authoritative) and best-effort the Stripe price
                // (the local flag already makes the video unbuyable, so a Stripe hiccup can't strand money).
                var stripePriceIds = await _prices.DeactivateForTarget(ContentTargetType.Video, videoId);
                foreach (var pid in stripePriceIds)
                {
                    try { await _stripe.TogglePriceState(pid); } catch { /* Stripe-side best-effort */ }
                }
            }

            await _films.SetAccessFlags(videoId, isPublic, includedInSub, freeForRegistered);
            return AccessSetOutcome.Ok;
        }
    }
}
