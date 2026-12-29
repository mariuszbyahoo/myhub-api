using MyHub.VideoHosting.DTOs.Collections;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    public enum CollectionAssignOutcome { Ok, CollectionNotFound, VideoNotFound }

    /// <summary>Result of setting a collection's one-time price. Mirrors AccessSetOutcome's vocabulary so
    /// the controller maps both the same way.</summary>
    public enum CollectionSetPriceOutcome { Ok, NotFound, PriceRequired, PaymentsNotConfigured, PriceBelowStripeMinimum }

    /// <summary>The one place that manages collections (courses) and their one-time price. CRUD is thin
    /// over the repo; pricing is the collection-shaped equivalent of AccessService's Vod path — it creates
    /// the one-time Stripe price + ContentPrice mapping targeting ContentTargetType.Collection, and
    /// deactivates it on removal. A collection is a purchasable target exactly like a video, so the webhook
    /// grant / resolver / checkout paths need no collection-specific code (they key off the ContentPrice
    /// mapping's TargetType/TargetId).</summary>
    public interface ICollectionService
    {
        Task<CollectionDto> CreateAsync(string name, string description);
        Task<IReadOnlyList<CollectionDto>> GetAllAsync();
        Task<CollectionDetailsDto?> GetByIdAsync(Guid id);
        Task<bool> RenameAsync(Guid id, string name, string description);
        /// <summary>Deletes the collection. Deactivates its active one-time price first (so no dead buy
        /// button survives) and returns member videos to the default grouping (FK SetNull). Already-granted
        /// entitlements are lifetime and are not revoked.</summary>
        Task<bool> DeleteAsync(Guid id);
        Task<CollectionAssignOutcome> AssignVideoAsync(Guid collectionId, Guid videoId);
        Task<CollectionAssignOutcome> UnassignVideoAsync(Guid collectionId, Guid videoId);
        /// <summary>Sets (or reprices) the collection's one-time price. Repricing deactivates the previous
        /// price (local + best-effort Stripe) before creating the new one.</summary>
        Task<CollectionSetPriceOutcome> SetPriceAsync(Guid collectionId, OneTimePriceInfo price);
        /// <summary>Deactivates the collection's active one-time price (local authoritative + best-effort
        /// Stripe). False if the collection doesn't exist.</summary>
        Task<bool> RemovePriceAsync(Guid collectionId);
    }
}
