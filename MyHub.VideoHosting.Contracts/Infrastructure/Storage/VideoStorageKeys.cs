using System;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// The ONE place that maps a video's identifiers to its R2 keys. R2 keys are laid out under the
    /// PROCESSING-JOB id (videos/{jobId}/...), which is distinct from the metadata id that ContentPrices and
    /// /Playback key off. Playback resolves the master-playlist key from the EXPLICIT job id here — it never
    /// re-parses the job id out of a stored path string (the implicit assumption this removes).
    /// </summary>
    public static class VideoStorageKeys
    {
        public const string MasterPlaylistFileName = "master.m3u8";

        /// <summary>The R2 key of the HLS master playlist for a video, built from its explicit job id
        /// (videos/{jobId}/master.m3u8). Falls back to the stored path only for legacy rows that predate
        /// the JobId column (jobId == null).</summary>
        public static string MasterPlaylistKey(Guid? jobId, string? legacyHlsMasterPlaylistPath)
        {
            if (jobId.HasValue && jobId.Value != Guid.Empty)
                return $"videos/{jobId.Value}/{MasterPlaylistFileName}";
            return legacyHlsMasterPlaylistPath ?? string.Empty;
        }
    }
}
