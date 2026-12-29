using System;

namespace MyHub.VideoHosting.DTOs.Processing
{
    /// <summary>Body of POST /Processing/presign — the client declares what it's about to upload; the
    /// server chooses the R2 key and returns a presigned PUT URL.</summary>
    public class PresignUploadRequestDto
    {
        public string FileName { get; set; } = string.Empty;
        public string? ContentType { get; set; }
        /// <summary>
        /// Size of the file the client is about to PUT, in bytes. REQUIRED: the bytes go straight to R2,
        /// so this declaration is the only thing the per-file size cap and the storage quota can be
        /// enforced against.
        /// </summary>
        public long? SizeBytes { get; set; }
        public string? VideoFormat { get; set; }
        // Optional poster: when set, presign also returns a thumbnail PUT URL so the poster rides
        // direct-to-R2 next to the source.
        public string? ThumbnailFileName { get; set; }
        public string? ThumbnailContentType { get; set; }
    }

    /// <summary>Response of POST /Processing/presign. The client PUTs the bytes directly to <see cref="Url"/>
    /// (with the same Content-Type), then calls /Processing/complete with <see cref="JobId"/> and
    /// <see cref="Key"/>.</summary>
    public class PresignUploadResponseDto
    {
        public Guid JobId { get; set; }
        public string Key { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string VideoFormat { get; set; } = string.Empty;
        // Present only when the request declared a thumbnail — the client PUTs the poster here, then passes
        // ThumbnailKey to /complete.
        public string? ThumbnailKey { get; set; }
        public string? ThumbnailUrl { get; set; }
    }

    /// <summary>Body of POST /Processing/complete — after a direct-to-R2 upload, enqueue the transcode job
    /// for the server-chosen key.</summary>
    public class CompleteUploadRequestDto
    {
        public Guid JobId { get; set; }
        public string Key { get; set; } = string.Empty;
        public string? FileName { get; set; }
        /// <summary>
        /// Size of the uploaded source in bytes — the same value declared at presign. REQUIRED: it is
        /// re-validated here (so a client that skips presign cannot smuggle a job in) and persisted on
        /// the job as the instance's storage accounting.
        /// </summary>
        public long? SizeBytes { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Length { get; set; }
        public string? VideoType { get; set; }
        public string? VideoFormat { get; set; }
        // Optional poster key (from presign); guarded to sources/{jobId}/ server-side.
        public string? ThumbnailKey { get; set; }
        // VR descriptor fields (null for 2D) — carried the same way the multipart /upload does.
        public string? StereoMode { get; set; }
        public string? ScreenType { get; set; }
        public bool? Is3d { get; set; }
    }
}
