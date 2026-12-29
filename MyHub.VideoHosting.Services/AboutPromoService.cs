using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>The sole mutator of the /about promo set (see <see cref="IAboutPromoService"/>).</summary>
    public class AboutPromoService : IAboutPromoService
    {
        private readonly IAboutPromoRepository _repo;
        private readonly IPromoEligibility _eligibility;

        public AboutPromoService(IAboutPromoRepository repo, IPromoEligibility eligibility)
        {
            _repo = repo;
            _eligibility = eligibility;
        }

        public async Task<PromoSetOutcome> SetPromoAsync(Guid videoId, bool isPromo)
        {
            if (!isPromo)
            {
                await _repo.RemoveAsync(videoId); // idempotent
                return PromoSetOutcome.Ok;
            }

            // Invariant (shared predicate): CanBePromo = !HasActiveOneTimePrice && format != VR. Reject
            // loudly (409) — never a silent no-op.
            // (a) A film with an active one-time price is NOT eligible to be promo.
            if (await _eligibility.HasActiveOneTimePriceAsync(videoId))
                return PromoSetOutcome.PriceConflict;
            // (b) A VR film can't inline-play in the carousel (needs the DeoVR handoff) -> not eligible.
            if (await _eligibility.IsFormatPromoIneligibleAsync(videoId))
                return PromoSetOutcome.FormatNotEligible;

            // Marking, in ONE transaction: drop any FeaturedVideos row (promo and Featured are mutually
            // exclusive) then append at Position = max+1. Returns false only when the film doesn't exist.
            var added = await _repo.AddAsync(videoId);
            return added ? PromoSetOutcome.Ok : PromoSetOutcome.NotFound;
        }

        public async Task<bool> ReorderAsync(IList<Guid> orderedVideoIds)
        {
            var ids = orderedVideoIds ?? new List<Guid>();
            var current = await _repo.GetOrderedIdsAsync();
            // The submitted set must be EXACTLY the current promo set — same members, no dupes, none
            // missing, no non-promo id. Anything else is a 400 (fail loud, don't silently drop).
            if (ids.Count != current.Count) return false;
            if (ids.Distinct().Count() != ids.Count) return false;
            if (!ids.ToHashSet().SetEquals(current)) return false;

            await _repo.SetOrderAsync(ids);
            return true;
        }

        public Task<List<PromoVideoInfo>> GetOrderedAsync() => _repo.GetOrderedAsync();

        public Task<List<PromoFilmRef>> ListPromoFilmsAsync() => _repo.ListPromoFilmsAsync();
    }
}
