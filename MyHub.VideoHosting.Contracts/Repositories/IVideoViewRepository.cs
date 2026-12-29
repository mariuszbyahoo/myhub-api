using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>The access-relevant state of a video, as the view counter needs it (KAN-159).</summary>
    /// <param name="IsPlayable">TRUE when a completed HLS transcode exists (the playback mint would not 404).</param>
    public sealed record VideoViewAccessInfo(bool IsPublic, bool IncludedInSubscription, bool FreeForRegistered, bool IsPlayable);

    /// <summary>Persistence for view counting (KAN-159): de-duplicated view rows plus the denormalised total.</summary>
    public interface IVideoViewRepository
    {
        /// <summary>The video's access flags, or null when no such video exists.</summary>
        Task<VideoViewAccessInfo?> GetAccessInfoAsync(Guid videoId, CancellationToken ct = default);

        /// <summary>
        /// In ONE transaction, serialised per (video, viewer): when the viewer has no view of the video newer than
        /// <paramref name="nowUtc"/> - <paramref name="dedupWindow"/>, insert a view row and increment the video's
        /// ViewCount by one. Returns TRUE when a view was counted, FALSE for a duplicate.
        /// </summary>
        Task<bool> TryRecordViewAsync(Guid videoId, string viewerKey, DateTime nowUtc, TimeSpan dedupWindow, CancellationToken ct = default);

        /// <summary>Deletes view rows older than <paramref name="cutoffUtc"/>. ViewCount is not touched. Returns the row count.</summary>
        Task<int> PurgeOlderThanAsync(DateTime cutoffUtc, CancellationToken ct = default);
    }
}
