using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Views
{
    /// <summary>
    /// KAN-159 view counting. Rules (approved 2026-10-25): a view counts after ≥ 10 s of playback reported by the
    /// player; one view per viewer per video per 24 h; anonymous views on public videos count; only callers who
    /// may play the video are counted (the access decision is delegated to <see cref="IContentAccessResolver"/>,
    /// never re-implemented here).
    /// </summary>
    public class VideoViewService : IVideoViewService
    {
        /// <summary>One counted view per viewer per video within this window.</summary>
        public static readonly TimeSpan DedupWindow = TimeSpan.FromHours(24);

        /// <summary>View rows older than this are purged; ViewCount keeps the total. Must exceed <see cref="DedupWindow"/>.</summary>
        public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

        private readonly IVideoViewRepository _views;
        private readonly IContentAccessResolver _access;
        private readonly ViewerKeyDeriver _keys;
        private readonly TimeProvider _clock;

        public VideoViewService(IVideoViewRepository views, IContentAccessResolver access, ViewerKeyDeriver keys, TimeProvider clock)
        {
            _views = views;
            _access = access;
            _keys = keys;
            _clock = clock;
        }

        public async Task<ViewRecordOutcome> RecordViewAsync(Guid videoId, string? userId, string clientIp, string? userAgent, CancellationToken ct = default)
        {
            var info = await _views.GetAccessInfoAsync(videoId, ct);
            if (info == null) return ViewRecordOutcome.VideoNotFound;
            // Mirrors the playback mint: no completed transcode means nothing could have been played.
            if (!info.IsPlayable) return ViewRecordOutcome.NotPlayable;

            var isAnonymous = string.IsNullOrWhiteSpace(userId);
            if (!await _access.CanAccessVideoAsync(userId!, videoId, info.IsPublic, info.IncludedInSubscription, info.FreeForRegistered))
                return ViewRecordOutcome.AccessDenied;

            var now = _clock.GetUtcNow();
            var viewerKey = isAnonymous
                ? _keys.ForAnonymous(clientIp, userAgent, now)
                : ViewerKeyDeriver.ForUser(userId!);

            var counted = await _views.TryRecordViewAsync(videoId, viewerKey, now.UtcDateTime, DedupWindow, ct);
            return counted ? ViewRecordOutcome.Counted : ViewRecordOutcome.AlreadyCounted;
        }

        public Task<int> PurgeExpiredViewsAsync(CancellationToken ct = default) =>
            _views.PurgeOlderThanAsync(_clock.GetUtcNow().UtcDateTime - Retention, ct);
    }
}
