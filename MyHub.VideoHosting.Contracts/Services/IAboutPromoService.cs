using MyHub.VideoHosting.Contracts.Repositories;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>Outcome of a mark/unmark. <c>PriceConflict</c> = the film has an active one-time price, so
    /// it is not eligible to be promo (the promo↔pricing invariant). <c>FormatNotEligible</c> = the film is
    /// VR, which can't inline-play in the carousel. Both are 409s, never a silent no-op.</summary>
    public enum PromoSetOutcome { Ok, NotFound, PriceConflict, FormatNotEligible }

    /// <summary>The ONE place that mutates the /about promo set. Controllers call here; nothing else
    /// writes AboutPromoVideos. Marking is transactional (validate eligibility -> drop any Featured row ->
    /// append at max+1); unmarking removes + closes the gap; reordering rewrites contiguous positions after
    /// validating the submitted set is exactly the current promo set.</summary>
    public interface IAboutPromoService
    {
        /// <summary>Mark or unmark a film. Marking a priced film is rejected (<c>PriceConflict</c>);
        /// marking a nonexistent film is <c>NotFound</c>. Marking also removes the film from FeaturedVideos
        /// in the same transaction (promo and Featured are mutually exclusive).</summary>
        Task<PromoSetOutcome> SetPromoAsync(Guid videoId, bool isPromo);

        /// <summary>Reorder the carousel. Returns false (=> 400) if the submitted set is not exactly the
        /// current promo set (any non-promo id, or any current promo missing).</summary>
        Task<bool> ReorderAsync(IList<Guid> orderedVideoIds);

        /// <summary>Promo films in carousel order.</summary>
        Task<List<PromoVideoInfo>> GetOrderedAsync();

        /// <summary>Promo-marked 2D films as { id, title, thumbnailName } — the VideoShowcase film pool.</summary>
        Task<List<PromoFilmRef>> ListPromoFilmsAsync();
    }
}
