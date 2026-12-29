using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// Tracks one video transcode job (upload -> ffmpeg HLS ladder -> storage). Enables
    /// background processing via Hangfire and crash-recovery of interrupted jobs.
    /// </summary>
    public class ProcessingJob
    {
        public Guid Id { get; set; }

        /// <summary>Original source file name (e.g. "clip.mp4").</summary>
        public string SourceFileName { get; set; } = string.Empty;

        /// <summary>Storage-relative path of the uploaded source object (e.g. "sources/{jobId}/source.mp4").</summary>
        public string SourceStoragePath { get; set; } = string.Empty;

        public ProcessingJobStatus Status { get; set; }

        /// <summary>Error message when Status == Failed.</summary>
        public string? ErrorMessage { get; set; }

        // Film metadata supplied at job initialization.
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;

        /// <summary>Format HH:MM:SS, e.g. "00:09:36" (optional; informational).</summary>
        public string Length { get; set; } = string.Empty;

        /// <summary>Paid/free flag (existing VideoMetadata.VideoType semantics), e.g. "Premium"/"Free".</summary>
        public string VideoType { get; set; } = "Premium";

        /// <summary>Upload-time 2D/VR declaration — routes to the storage provider + pipeline path.</summary>
        public VideoFormat VideoFormat { get; set; } = VideoFormat.TwoD;

        // ── VR descriptor fields (carried upload -> job -> VideoMetadata; consumed by the DeoVR descriptor).
        /// <summary>Whether this VR video is stereoscopic 3D. NULL for 2D uploads.</summary>
        public bool? Is3d { get; set; }
        /// <summary>DeoVR stereo mode: "tb" (top-bottom), "sbs" (side-by-side), "off" (mono). NULL for 2D.</summary>
        public string? StereoMode { get; set; }
        /// <summary>DeoVR screen type: "sphere","dome","flat","fisheye","mkx200","rf52". NULL for 2D.</summary>
        public string? ScreenType { get; set; }

        /// <summary>Thumbnail storage path once uploaded (optional).</summary>
        public string? ThumbnailFileName { get; set; }

        /// <summary>VideoMetadata id, set after processing completes successfully.</summary>
        public Guid? VideoMetadataId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }

        /// <summary>ASP.NET Identity user id of the uploader.</summary>
        public string? UploaderId { get; set; }

        /// <summary>Encoding progress 0-99; NULL means none reported yet.</summary>
        public int? ProgressPercent { get; set; }

        /// <summary>
        /// Size of the source file in bytes, as admitted by the upload validator. NULL on legacy rows
        /// created before the column existed. Summed across non-failed jobs to measure the instance
        /// against its storage quota — for the presigned flow this is the size the client DECLARED at
        /// presign (the bytes never transit the API), so it is a capacity measure, not an audit.
        /// </summary>
        public long? SizeBytes { get; set; }
    }

    public enum ProcessingJobStatus
    {
        Queued = 0,        // source uploaded, waiting for an ffmpeg slot
        Processing = 1,    // ffmpeg transcoding
        Uploading = 2,     // uploading HLS outputs to storage
        Completed = 3,
        Failed = 4
    }
}
