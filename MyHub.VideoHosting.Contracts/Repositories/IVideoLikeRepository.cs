using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>The caller's like state for a video after a like/unlike (KAN-160).</summary>
    /// <param name="Liked">TRUE when the caller now likes the video.</param>
    /// <param name="LikeCount">The video's denormalised like total after the change.</param>
    public sealed record VideoLikeState(bool Liked, int LikeCount);

    /// <summary>Persistence for likes (KAN-160): one row per (user, video) plus the denormalised total.</summary>
    public interface IVideoLikeRepository
    {
        /// <summary>
        /// Idempotently sets whether <paramref name="userId"/> likes <paramref name="videoId"/>. In ONE transaction:
        /// insert-if-absent (or delete-if-present) the like row and, only when a row was actually inserted (deleted),
        /// add +1 (-1) to the video's LikeCount. Returns null when no such video exists.
        /// </summary>
        /// <param name="userId">The authenticated user id; normalised to lowercase before use.</param>
        Task<VideoLikeState?> SetLikeAsync(Guid videoId, string userId, bool like, DateTime nowUtc, CancellationToken ct = default);
    }
}
