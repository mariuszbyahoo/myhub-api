using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;

namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    public class HlsLadderResult
    {
        /// <summary>Master playlist path relative to the output directory.</summary>
        public string MasterPlaylistRelativePath { get; set; } = "master.m3u8";
        /// <summary>Quality label (e.g. "1080p") -> variant playlist path relative to the output dir.</summary>
        public IReadOnlyDictionary<string, string> Qualities { get; set; } = new Dictionary<string, string>();
        /// <summary>Selected ladder heights, low-to-high.</summary>
        public IReadOnlyList<int> Heights { get; set; } = Array.Empty<int>();
        /// <summary>
        /// Source duration in whole seconds, probed by ffprobe (format=duration) on the source before the
        /// encode. Null when the probe returned nothing usable — a missing duration never fails a transcode.
        /// </summary>
        public int? DurationSeconds { get; set; }
    }

    /// <summary>
    /// Reads a video's duration. Used by the one-off duration backfill for videos transcoded before
    /// VideoMetadata.DurationSeconds existed; the transcode pipeline itself probes inside the transcoder.
    /// </summary>
    public interface IVideoDurationProbe
    {
        /// <summary>ffprobe a local media file. Null when the duration cannot be determined.</summary>
        Task<int?> ProbeFileAsync(string path, CancellationToken ct);

        /// <summary>
        /// Total duration of a COMPLETE HLS media (variant) playlist — the sum of its #EXTINF segment
        /// durations. Null when the text is not a finished VOD playlist (no #EXT-X-ENDLIST) or has no segments.
        /// </summary>
        int? FromHlsMediaPlaylist(string playlistText);
    }

    /// <summary>
    /// Transcodes a local source video into an adaptive HLS ladder (libx264, no upscaling) written under
    /// an output directory. Both the 2D and VR ladders top at 2160 (the VR 8K rungs are deferred — an
    /// OOM/multi-hour risk on the current VPS); the VR ladder (<paramref name="format"/> ==
    /// <see cref="VideoFormat.VR"/>) is 360-tuned — the same heights as 2D at much higher bitrates, the
    /// full equirectangular frame preserved (scale by height, width auto-even -> no crop/reprojection),
    /// and rungs above the source height skipped (no upscale).
    /// </summary>
    public interface IHlsLadderTranscoder
    {
        Task<HlsLadderResult> TranscodeAsync(string sourcePath, string outputDir, CancellationToken ct,
            Func<int, Task>? onProgress = null, int? durationSeconds = null, VideoFormat format = VideoFormat.TwoD);
    }
}
