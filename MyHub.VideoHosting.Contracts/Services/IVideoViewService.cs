using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>Why a view report did or did not count. Internal only: the endpoint answers 204 for every outcome.</summary>
    public enum ViewRecordOutcome
    {
        Counted,
        AlreadyCounted,
        VideoNotFound,
        NotPlayable,
        AccessDenied,
    }

    /// <summary>View counting (KAN-159).</summary>
    public interface IVideoViewService
    {
        /// <summary>
        /// Records a view reported by the player after at least 10 s of playback. Counts only when the caller may
        /// play the video (ContentAccessResolver) and has no counted view of it in the last 24 h.
        /// </summary>
        /// <param name="userId">The authenticated user id, or null for an anonymous caller.</param>
        /// <param name="clientIp">The client IP after forwarded-headers processing. Hashed (salted) for anonymous callers, never stored.</param>
        /// <param name="userAgent">The request User-Agent. Hashed (salted) for anonymous callers, never stored.</param>
        Task<ViewRecordOutcome> RecordViewAsync(Guid videoId, string? userId, string clientIp, string? userAgent, CancellationToken ct = default);

        /// <summary>Deletes view rows past the retention window (30 days). Returns the number deleted.</summary>
        Task<int> PurgeExpiredViewsAsync(CancellationToken ct = default);
    }
}
