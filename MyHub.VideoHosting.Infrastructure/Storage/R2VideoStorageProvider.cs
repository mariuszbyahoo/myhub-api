using Amazon.S3;
using Amazon.S3.Model;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Storage
{
    /// <summary>
    /// Cloudflare R2 storage provider for the 2D (SFW) path, using the S3-compatible API.
    /// Private-bucket read access is granted via S3 presigned GET URLs (the signed-access
    /// mechanism). For HLS delivery a Cloudflare Worker / custom domain (R2Options.PublicBaseUrl)
    /// can front the bucket — that Worker is a Cloudflare-side artifact wired in Phase 5.
    /// </summary>
    public class R2VideoStorageProvider : IVideoStorageProvider, IStorageHealthProbe
    {
        /// <summary>The configuration key whose absence leaves this provider without an S3 client.</summary>
        public const string AccountIdKey = R2Options.SectionName + ":AccountId";

        private readonly R2Options _options;
        // NULL when Storage:R2:AccountId is blank (an unconfigured local/dev box). The AWS SDK rejects the
        // resulting "https://.r2.cloudflarestorage.com" ServiceURL in AmazonS3Client's constructor, so the
        // client is simply not built; every storage call then fails with a clear config error instead.
        // Production never gets here unconfigured: Program.cs refuses to start there (see AccountIdKey).
        private readonly IAmazonS3? _client;

        public VideoFormat Format => VideoFormat.TwoD;

        /// <summary>True when an S3 client exists, i.e. Storage:R2:AccountId was configured.</summary>
        public bool IsConfigured => _client != null;

        private IAmazonS3 S3 => _client ?? throw new InvalidOperationException(
            $"Cloudflare R2 storage is not configured: '{AccountIdKey}' is blank, so no storage operation can run. Set it (with the other Storage:R2:* keys) to use video storage.");

        public R2VideoStorageProvider(R2Options options, ILogger<R2VideoStorageProvider>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            if (string.IsNullOrWhiteSpace(_options.AccountId))
            {
                // Truly harmless placeholder: no client, no startup crash. Logged so the gap is visible.
                logger?.LogWarning(
                    "'{Key}' is blank: R2 video storage is disabled (no S3 client created). Uploads, deletes, downloads, signed URLs and the /health bucket probe will fail until it is set.",
                    AccountIdKey);
                return;
            }

            var config = new AmazonS3Config
            {
                // R2 S3 endpoint; the client only performs I/O when a method is actually called.
                ServiceURL = $"https://{_options.AccountId}.r2.cloudflarestorage.com",
                ForcePathStyle = true,
                // R2 ignores region but the SigV4 signer needs a value; "auto" is R2's convention.
                AuthenticationRegion = "auto",
                // Cloudflare R2 does not implement AWS SDK v4's default streaming checksum trailer
                // (STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER); only calculate/validate checksums
                // when the operation actually requires it, which R2 supports.
                RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = Amazon.Runtime.ResponseChecksumValidation.WHEN_REQUIRED
            };

            _client = new AmazonS3Client(_options.AccessKeyId, _options.SecretAccessKey, config);
        }

        public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry)
        {
            // Local SigV4 signing — no network. The client PUTs the bytes straight to R2 with this URL and
            // the same Content-Type; the API never sees the payload.
            var request = new GetPreSignedUrlRequest
            {
                BucketName = _options.BucketName,
                Key = Normalize(storagePath),
                Verb = HttpVerb.PUT,
                Expires = DateTime.UtcNow.Add(expiry),
                ContentType = contentType,
            };
            return S3.GetPreSignedURL(request);
        }

        public async Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null)
        {
            var request = new PutObjectRequest
            {
                BucketName = _options.BucketName,
                Key = Normalize(storagePath),
                InputStream = content,
                ContentType = contentType,
                AutoCloseStream = false,
                // R2 does not implement AWS SigV4 streaming/chunked payload signing
                // (STREAMING-AWS4-HMAC-SHA256-PAYLOAD); send an UNSIGNED-PAYLOAD instead.
                // The transfer is still TLS-protected and SigV4-authenticated on headers.
                DisablePayloadSigning = true
            };
            if (contentLength.HasValue) request.Headers.ContentLength = contentLength.Value;
            await S3.PutObjectAsync(request, ct);
        }

        public async Task DeleteAsync(string storagePath, CancellationToken ct = default)
        {
            try
            {
                await S3.DeleteObjectAsync(_options.BucketName, Normalize(storagePath), ct);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Already gone — treat as success.
            }
        }

        public async Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default)
        {
            var normalized = Normalize(storagePath);
            if (string.IsNullOrEmpty(normalized)) return false;
            try
            {
                await S3.GetObjectMetadataAsync(_options.BucketName, normalized, ct); // HEAD
                return true;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false; // definitively gone
            }
            // Any other error (auth, network, R2 hiccup) propagates: the retry guard treats an ambiguous
            // result as "still there" so a transient blip doesn't discard a good source.
        }

        public async Task DeletePrefixAsync(string prefix, CancellationToken ct = default)
        {
            var normalized = Normalize(prefix);
            if (string.IsNullOrEmpty(normalized)) return;
            string continuationToken = null;
            do
            {
                var list = await S3.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _options.BucketName,
                    Prefix = normalized,
                    ContinuationToken = continuationToken
                }, ct);

                if (list.S3Objects != null && list.S3Objects.Count > 0)
                {
                    var del = new DeleteObjectsRequest { BucketName = _options.BucketName };
                    foreach (var o in list.S3Objects) del.AddKey(o.Key);
                    await S3.DeleteObjectsAsync(del, ct); // throws on error (fail loud — no silent orphans)
                }

                continuationToken = list.IsTruncated == true ? list.NextContinuationToken : null;
            }
            while (continuationToken != null);
        }

        public async Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default)
        {
            var response = await S3.GetObjectAsync(_options.BucketName, Normalize(storagePath), ct);
            return response.ResponseStream;
        }

        public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry)
        {
            var request = new GetPreSignedUrlRequest
            {
                BucketName = _options.BucketName,
                Key = Normalize(storagePath),
                Verb = HttpVerb.GET,
                Expires = DateTime.UtcNow.Add(expiry)
            };
            return S3.GetPreSignedURLAsync(request);
        }

        public async Task ProbeAsync(CancellationToken ct)
        {
            // HEAD bucket: a single metadata call (no listing, no object read) that fails on a wrong
            // endpoint, rejected credentials or a missing bucket. Exceptions propagate to the health check.
            await S3.HeadBucketAsync(new HeadBucketRequest { BucketName = _options.BucketName }, ct);
        }

        private static string Normalize(string storagePath) => storagePath?.TrimStart('/') ?? string.Empty;
    }
}
