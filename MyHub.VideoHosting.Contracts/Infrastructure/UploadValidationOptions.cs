namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Upload admission rules, enforced at presign time (before any byte reaches R2) and again when the
    /// upload is completed.
    ///
    /// WHY: the presigned direct-to-R2 flow hands an authenticated creator a signed PUT URL for a
    /// server-chosen key. Without admission rules that URL is an unbounded write into the tenant's paid
    /// storage for ANY file type of ANY size — a single bad (or careless) upload can park a 400 GB
    /// non-video blob in the bucket, and nothing downstream rejects it: ffmpeg simply fails hours later.
    /// Refusing at presign turns that into an immediate, cheap 4xx.
    ///
    /// Every limit is configurable; the defaults below are what an unconfigured instance runs with.
    /// The flat UPLOAD_* environment variables win over the nested Upload:* appsettings keys (the same
    /// precedence the transcode timeouts use — see <see cref="TranscodeTimeoutOptions"/>).
    /// </summary>
    public class UploadValidationOptions
    {
        /// <summary>Source-video extensions accepted at presign (comma-separated, leading dot optional).</summary>
        public const string DefaultAllowedExtensions = "mp4,mov,mkv,webm,avi,m4v";

        /// <summary>
        /// Content types accepted at presign — the MIME counterparts of
        /// <see cref="DefaultAllowedExtensions"/>. Deliberately excludes application/octet-stream:
        /// accepting it would make the MIME allowlist meaningless, since that is what a client sends
        /// when it declares nothing at all.
        /// </summary>
        public const string DefaultAllowedContentTypes =
            "video/mp4,video/quicktime,video/x-matroska,video/webm,video/x-msvideo,video/x-m4v";

        /// <summary>Poster extensions — matches what the through-API upload path has always accepted.</summary>
        public const string DefaultAllowedThumbnailExtensions = "jpg,jpeg,png,webp";

        /// <summary>Poster content types, the MIME counterparts of <see cref="DefaultAllowedThumbnailExtensions"/>.</summary>
        public const string DefaultAllowedThumbnailContentTypes = "image/jpeg,image/png,image/webp";

        /// <summary>10 GiB — comfortably above a long 4K source, far below "someone is using us as a backup drive".</summary>
        public const long DefaultMaxFileSizeBytes = 10L * 1024 * 1024 * 1024;

        /// <summary>
        /// 500 GiB of accepted source video per instance. There is no per-account quota concept in the
        /// product yet, so this is the global per-instance ceiling the issue asks for; when accounts grow
        /// a quota of their own this value becomes its default.
        /// </summary>
        public const long DefaultStorageQuotaBytes = 500L * 1024 * 1024 * 1024;

        public string AllowedExtensions { get; set; } = DefaultAllowedExtensions;
        public string AllowedContentTypes { get; set; } = DefaultAllowedContentTypes;
        public string AllowedThumbnailExtensions { get; set; } = DefaultAllowedThumbnailExtensions;
        public string AllowedThumbnailContentTypes { get; set; } = DefaultAllowedThumbnailContentTypes;

        /// <summary>Largest single source file admitted. Non-positive disables the cap.</summary>
        public long MaxFileSizeBytes { get; set; } = DefaultMaxFileSizeBytes;

        /// <summary>
        /// Total declared source bytes this instance will accept. Non-positive disables the quota
        /// (unlimited) — an explicit, documented escape hatch, not a default any path takes.
        /// </summary>
        public long StorageQuotaBytes { get; set; } = DefaultStorageQuotaBytes;

        public bool IsExtensionAllowed(string? fileName) => Matches(AllowedExtensions, ExtensionOf(fileName));

        public bool IsContentTypeAllowed(string? contentType) => Matches(AllowedContentTypes, MediaTypeOf(contentType));

        public bool IsThumbnailExtensionAllowed(string? fileName) => Matches(AllowedThumbnailExtensions, ExtensionOf(fileName));

        public bool IsThumbnailContentTypeAllowed(string? contentType) => Matches(AllowedThumbnailContentTypes, MediaTypeOf(contentType));

        /// <summary>The allowlist as a human-readable ".mp4, .mov, …" for the error message the client sees.</summary>
        public string DescribeAllowedExtensions() => Describe(AllowedExtensions, "." );

        public string DescribeAllowedContentTypes() => Describe(AllowedContentTypes, string.Empty);

        public string DescribeAllowedThumbnailExtensions() => Describe(AllowedThumbnailExtensions, ".");

        public string DescribeAllowedThumbnailContentTypes() => Describe(AllowedThumbnailContentTypes, string.Empty);

        /// <summary>Normalized, dot-less, lower-case extension of a file name ("" when there is none).</summary>
        private static string ExtensionOf(string? fileName)
            => (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).TrimStart('.').Trim().ToLowerInvariant();

        /// <summary>Bare media type of a Content-Type header — parameters ("; charset=…") dropped.</summary>
        private static string MediaTypeOf(string? contentType)
        {
            var value = (contentType ?? string.Empty).Trim();
            var semicolon = value.IndexOf(';');
            if (semicolon >= 0) value = value[..semicolon];
            return value.Trim().ToLowerInvariant();
        }

        private static bool Matches(string allowList, string candidate)
        {
            if (string.IsNullOrEmpty(candidate)) return false;
            foreach (var entry in Split(allowList))
                if (string.Equals(entry, candidate, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string Describe(string allowList, string prefix)
            => string.Join(", ", Split(allowList).Select(e => prefix + e));

        private static IEnumerable<string> Split(string allowList)
            => (allowList ?? string.Empty)
                .Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.TrimStart('.').ToLowerInvariant())
                .Where(e => e.Length > 0);
    }
}
