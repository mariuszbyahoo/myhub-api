using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>
    /// The editorial "Polecane" (Featured) shelf: an admin-curated, admin-ordered list of videos.
    /// Membership + order live in the FeaturedVideos table (not on VideoMetadata), so a reorder touches
    /// only this small table and a deleted video falls off the shelf via FK cascade.
    /// </summary>
    public interface IFeaturedRepository
    {
        /// <summary>Featured tiles in shelf order (Position asc), each carrying access flags + ThumbnailName.</summary>
        /// <remarks><paramref name="viewerUserId"/> (null = anonymous) only fills the per-user tile fields (KAN-164).</remarks>
        Task<List<FilmTileDto>> GetOrderedAsync(string? viewerUserId = null);
        /// <summary>Featured video ids in shelf order — for the reorder set-validation.</summary>
        Task<List<Guid>> GetOrderedIdsAsync();
        /// <summary>Append a video to the shelf. Returns false if the video does not exist; idempotent if already featured.</summary>
        Task<bool> AddAsync(Guid videoId);
        /// <summary>Remove a video from the shelf. Idempotent (removing a non-featured video is a no-op).</summary>
        Task RemoveAsync(Guid videoId);
        /// <summary>Rewrite Position from the given order (gapless, 0..n-1). Caller must have validated the set matches.</summary>
        Task SetOrderAsync(IList<Guid> orderedVideoIds);
    }
}
