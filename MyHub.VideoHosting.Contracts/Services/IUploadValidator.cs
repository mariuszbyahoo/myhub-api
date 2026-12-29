namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// One rejected upload: the HTTP status to answer with, a stable machine-readable code the client
    /// can branch on, and a human-readable message. Codes are part of the API contract — rename one and
    /// you break the SPA's error handling.
    /// </summary>
    public sealed record UploadValidationError(int StatusCode, string Code, string Message)
    {
        // 400 — the declaration itself is unusable.
        public const string ExtensionNotAllowed = "upload_extension_not_allowed";
        public const string ContentTypeNotAllowed = "upload_content_type_not_allowed";
        public const string SizeRequired = "upload_size_required";
        public const string ThumbnailExtensionNotAllowed = "upload_thumbnail_extension_not_allowed";
        public const string ThumbnailContentTypeNotAllowed = "upload_thumbnail_content_type_not_allowed";
        // 413 — the file is well-formed but too big for the per-file cap.
        public const string FileTooLarge = "upload_file_too_large";
        // 409 — the file fits, but the instance has no room left for it.
        public const string StorageQuotaExceeded = "upload_storage_quota_exceeded";
    }

    /// <summary>
    /// Admission control for the video upload path. Runs at presign — BEFORE a signed PUT URL exists —
    /// and again at complete, so a client that skipped the presign response cannot smuggle a job in.
    /// </summary>
    public interface IUploadValidator
    {
        /// <summary>
        /// Extension + MIME allowlist and the per-file size cap. <paramref name="declaredSizeBytes"/> is
        /// what the client says it is about to upload; it is required, because nothing else in the flow
        /// knows the size before the bytes are already in the bucket. A null
        /// <paramref name="contentType"/> means none is declared at this stage and only the extension
        /// allowlist applies. Returns null when the declaration is admissible.
        /// </summary>
        UploadValidationError? ValidateFile(string? fileName, string? contentType, long? declaredSizeBytes);

        /// <summary>Extension + MIME allowlist for the optional poster. Returns null when absent or admissible.</summary>
        UploadValidationError? ValidateThumbnail(string? fileName, string? contentType);

        /// <summary>
        /// Instance storage quota: already-accepted source bytes + this upload must fit. Returns null
        /// when it fits or when the quota is disabled.
        /// </summary>
        Task<UploadValidationError?> ValidateQuotaAsync(long declaredSizeBytes, CancellationToken ct = default);
    }
}
