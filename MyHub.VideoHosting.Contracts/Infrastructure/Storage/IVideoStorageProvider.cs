using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Provider-agnostic video object storage. Modelled on the dev branch's IBunnyStorageService:
    /// object I/O over storage-relative paths, plus time-limited signed read access for private
    /// buckets. CDN/delivery base-URL construction is the caller's concern.
    /// One implementation exists per <see cref="VideoFormat"/> and is selected via
    /// <see cref="IVideoStorageProviderResolver"/>.
    /// </summary>
    public interface IVideoStorageProvider
    {
        /// <summary>The video format this provider serves (used for routing/selection).</summary>
        VideoFormat Format { get; }

        /// <summary>Stream an object to storage. <paramref name="storagePath"/> is bucket-relative (e.g. "films/ABC.mp4").</summary>
        Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null);

        /// <summary>A presigned PUT URL letting a client upload directly to storage for the given key,
        /// bypassing the API data path (lifts the through-API size ceiling). Signing is LOCAL (no network
        /// round-trip); the URL is valid for <paramref name="expiry"/> and the client must send the same
        /// Content-Type.</summary>
        string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry);

        /// <summary>Delete an object. A missing object is treated as success.</summary>
        Task DeleteAsync(string storagePath, CancellationToken ct = default);

        /// <summary>
        /// True if the object exists (S3 HEAD). Used by the transcode retry guard to distinguish a
        /// transient failure (source still present -> worth retrying) from a genuinely-lost source
        /// (gone -> do not retry). A definitively-missing object returns false; ambiguous storage
        /// errors propagate so the caller can decide (it biases toward retrying, to not lose a good video).
        /// </summary>
        Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default);

        /// <summary>
        /// Delete EVERY object under a key prefix (e.g. "videos/{jobId}/"), including all HLS variant
        /// playlists and segments. An empty/missing prefix is treated as success. Used to fully remove a
        /// video's storage tree so nothing is orphaned.
        /// </summary>
        Task DeletePrefixAsync(string prefix, CancellationToken ct = default);

        /// <summary>Open a read stream for an object.</summary>
        Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default);

        /// <summary>
        /// Produce a time-limited signed URL granting read access to a private-bucket object
        /// (Cloudflare R2 presigned GET). This is the private-bucket protection mechanism for
        /// signed access.
        /// </summary>
        Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry);
    }
}
