using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Likes
{
    /// <summary>
    /// KAN-160 likes. Rules (approved 2026-10-25): registered users only (enforced by the endpoint's JwtBearer
    /// requirement), on any video they can see in the catalog. The catalog (<c>GET /Blobs/films</c>) and the film
    /// detail (<c>GET /Blobs/getMetadata</c>) show every existing video regardless of its access tier — the tier
    /// gates playback, not visibility — so "visible" is "exists", decided inside the repository transaction.
    /// </summary>
    public class VideoLikeService : IVideoLikeService
    {
        private readonly IVideoLikeRepository _likes;
        private readonly TimeProvider _clock;

        public VideoLikeService(IVideoLikeRepository likes, TimeProvider clock)
        {
            _likes = likes;
            _clock = clock;
        }

        public Task<VideoLikeState?> LikeAsync(Guid videoId, string userId, CancellationToken ct = default) =>
            _likes.SetLikeAsync(videoId, Require(userId), like: true, _clock.GetUtcNow().UtcDateTime, ct);

        public Task<VideoLikeState?> UnlikeAsync(Guid videoId, string userId, CancellationToken ct = default) =>
            _likes.SetLikeAsync(videoId, Require(userId), like: false, _clock.GetUtcNow().UtcDateTime, ct);

        private static string Require(string userId) =>
            string.IsNullOrWhiteSpace(userId)
                ? throw new ArgumentException("A registered user id is required to like a video.", nameof(userId))
                : userId;
    }
}
