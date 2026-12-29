namespace MyHub.VideoHosting.Infrastructure.Storage
{
    /// <summary>
    /// Cloudflare R2 configuration (S3-compatible). Bound from the "Storage:R2" configuration
    /// section; the sensitive values come from user-secrets / environment, never appsettings.
    /// </summary>
    public class R2Options
    {
        public const string SectionName = "Storage:R2";

        /// <summary>Cloudflare account id; forms the S3 endpoint https://{AccountId}.r2.cloudflarestorage.com.</summary>
        public string AccountId { get; set; } = string.Empty;

        /// <summary>R2 access key id (S3 credentials).</summary>
        public string AccessKeyId { get; set; } = string.Empty;

        /// <summary>R2 secret access key (S3 credentials).</summary>
        public string SecretAccessKey { get; set; } = string.Empty;

        /// <summary>Target R2 bucket (private) for 2D video objects.</summary>
        public string BucketName { get; set; } = string.Empty;

        /// <summary>
        /// Public delivery base URL for the bucket — a Cloudflare custom domain or Worker that
        /// fronts the private bucket for HLS delivery. Optional; signed presigned URLs are used
        /// for direct private-object access when this is not set.
        /// </summary>
        public string PublicBaseUrl { get; set; } = string.Empty;

        /// <summary>Default signed-URL validity (minutes) for presigned read access.</summary>
        public int SignedUrlExpiryMinutes { get; set; } = 120;

        /// <summary>
        /// Shared secret between the API and the media-delivery Cloudflare Worker; the API signs
        /// playback tokens with it (HMAC-SHA256) and the Worker validates them. From user-secrets.
        /// </summary>
        public string PlaybackSigningSecret { get; set; } = string.Empty;

        /// <summary>Playback token validity (minutes) — covers a full viewing session.</summary>
        public int PlaybackTokenTtlMinutes { get; set; } = 240;
    }
}
