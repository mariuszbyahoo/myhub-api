using MyHub.VideoHosting.DTOs.Collections;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Persists collections (named groupings of videos sold as a unit) and a video's membership
    /// (VideoMetadata.CollectionId). The price mapping itself lives in ContentPrices exactly like a video's
    /// one-time price — this repo only joins it for display (mirrors how FilmsRepository denormalises the
    /// price onto the tile), it never mutates it.</summary>
    public interface ICollectionRepository
    {
        /// <summary>Creates a collection and returns its projection (no videos yet, no price).</summary>
        Task<CollectionDto> Create(string name, string description);

        /// <summary>All collections, each with its video count and active one-time price (for the admin list
        /// and the customer course listing). Newest first.</summary>
        Task<IReadOnlyList<CollectionDto>> GetAll();

        /// <summary>A single collection with its member videos and active price, or null if it doesn't exist.
        /// ThumbnailUrl is left null for the controller to enrich (media base URL is an API concern).</summary>
        Task<CollectionDetailsDto?> GetById(Guid id);

        /// <summary>Rename / re-describe a collection. False if the collection doesn't exist.</summary>
        Task<bool> Rename(Guid id, string name, string description);

        /// <summary>Deletes a collection. Member videos' CollectionId is set to NULL (FK OnDelete=SetNull),
        /// so they simply return to the default (non-purchasable-as-a-unit) grouping. False if not found.
        /// Note: any Collection ContentPrice/Entitlement rows are keyed by the (now-gone) id and become inert
        /// — deactivate the price first if you don't want the id to keep resolving entitlements.</summary>
        Task<bool> Delete(Guid id);

        /// <summary>Sets a video's CollectionId. False if the video doesn't exist. (Caller validates the
        /// collection exists first.)</summary>
        Task<bool> AssignVideo(Guid collectionId, Guid videoId);

        /// <summary>Clears a video's CollectionId (back to the default grouping). False if the video doesn't
        /// exist.</summary>
        Task<bool> UnassignVideo(Guid videoId);

        /// <summary>Whether a collection with this id exists.</summary>
        Task<bool> Exists(Guid id);
    }
}
