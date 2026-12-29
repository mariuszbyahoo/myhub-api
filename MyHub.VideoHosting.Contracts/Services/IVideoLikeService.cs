using MyHub.VideoHosting.Contracts.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>Likes (KAN-160). Registered users only, on any video visible in the catalog.</summary>
    public interface IVideoLikeService
    {
        /// <summary>Idempotent like. Returns null when the video does not exist (or is not visible).</summary>
        Task<VideoLikeState?> LikeAsync(Guid videoId, string userId, CancellationToken ct = default);

        /// <summary>Idempotent unlike. Returns null when the video does not exist (or is not visible).</summary>
        Task<VideoLikeState?> UnlikeAsync(Guid videoId, string userId, CancellationToken ct = default);
    }
}
