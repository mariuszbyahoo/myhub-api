using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>
    /// Persistence for the /about promo carousel. Membership in AboutPromoVideos is the sole source of
    /// truth for "is promo" — never a boolean on VideoMetadata. Mutation is funnelled through
    /// AboutPromoService (the single mutation point); nothing else calls the mutating methods here.
    /// </summary>
    public interface IAboutPromoRepository
    {
        /// <summary>EXISTS check used by the access resolver — a promo film is publicly playable.</summary>
        Task<bool> IsPromoAsync(Guid videoId);

        /// <summary>Promo films in carousel order (Position asc), with the fields the player needs.</summary>
        Task<List<PromoVideoInfo>> GetOrderedAsync();

        /// <summary>Promo video ids in carousel order — for the reorder set-validation.</summary>
        Task<List<Guid>> GetOrderedIdsAsync();

        /// <summary>Append a film at Position = max+1. Returns false if the film does not exist; idempotent
        /// if already a promo.</summary>
        Task<bool> AddAsync(Guid videoId);

        /// <summary>Remove a film and close the Position gap (renumber the remainder contiguously), in one
        /// transaction. Idempotent (removing a non-promo is a no-op).</summary>
        Task RemoveAsync(Guid videoId);

        /// <summary>Rewrite Position gaplessly (0..n-1) from the given order. Caller has validated the set
        /// equals the current promo set.</summary>
        Task SetOrderAsync(IList<Guid> orderedVideoIds);

        /// <summary>The film's storage/encoding format, or null if the film does not exist. Used by the
        /// promo format invariant (a VR film can't inline-play in the carousel).</summary>
        Task<VideoFormat?> GetVideoFormatAsync(Guid videoId);

        /// <summary>Idempotent data fix: unmark every promo whose film is VR (VR can't inline-play), closing
        /// Position gaps as it goes. Returns the count removed. Safe to run on every startup.</summary>
        Task<int> RemoveVrPromosAsync();

        /// <summary>Promo-marked 2D films (carousel order) as { id, title, thumbnailName } — the pool a
        /// VideoShowcase section picks from, and what its renderer resolves ids against.</summary>
        Task<List<PromoFilmRef>> ListPromoFilmsAsync();
    }
}
