using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Repositories;

namespace MyHub.VideoHosting.Services.Processing
{
    /// <summary>
    /// Enforces <see cref="UploadValidationOptions"/> on the upload path. Pure checks (extension, MIME,
    /// per-file cap) are synchronous; the quota check reads the accepted-bytes total from the processing
    /// jobs table.
    /// </summary>
    public class UploadValidator : IUploadValidator
    {
        private readonly UploadValidationOptions _options;
        private readonly IProcessingRepository _repo;

        public UploadValidator(UploadValidationOptions options, IProcessingRepository repo)
        {
            _options = options;
            _repo = repo;
        }

        public UploadValidationError? ValidateFile(string? fileName, string? contentType, long? declaredSizeBytes)
        {
            if (!_options.IsExtensionAllowed(fileName))
                return new UploadValidationError(400, UploadValidationError.ExtensionNotAllowed,
                    $"Unsupported video file type. Allowed extensions: {_options.DescribeAllowedExtensions()}.");

            // A null content type means the caller declares none at this stage (the /complete path: the
            // object already sits in storage under the type presign signed for it), so the extension
            // allowlist alone governs. An empty or unknown declaration is still a rejection.
            if (contentType != null && !_options.IsContentTypeAllowed(contentType))
                return new UploadValidationError(400, UploadValidationError.ContentTypeNotAllowed,
                    $"Unsupported content type. Allowed content types: {_options.DescribeAllowedContentTypes()}.");

            // No size, no enforcement: the cap and the quota both need the client to say how big the file
            // is, because after presign the bytes go straight to R2 without passing through the API.
            if (declaredSizeBytes is null or <= 0)
                return new UploadValidationError(400, UploadValidationError.SizeRequired,
                    "sizeBytes is required and must be greater than zero.");

            if (_options.MaxFileSizeBytes > 0 && declaredSizeBytes > _options.MaxFileSizeBytes)
                return new UploadValidationError(413, UploadValidationError.FileTooLarge,
                    $"File is larger than the {Describe(_options.MaxFileSizeBytes)} per-file limit.");

            return null;
        }

        public UploadValidationError? ValidateThumbnail(string? fileName, string? contentType)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null; // the poster is optional

            if (!_options.IsThumbnailExtensionAllowed(fileName))
                return new UploadValidationError(400, UploadValidationError.ThumbnailExtensionNotAllowed,
                    $"Unsupported thumbnail file type. Allowed extensions: {_options.DescribeAllowedThumbnailExtensions()}.");

            if (contentType != null && !_options.IsThumbnailContentTypeAllowed(contentType))
                return new UploadValidationError(400, UploadValidationError.ThumbnailContentTypeNotAllowed,
                    $"Unsupported thumbnail content type. Allowed content types: {_options.DescribeAllowedThumbnailContentTypes()}.");

            return null;
        }

        public async Task<UploadValidationError?> ValidateQuotaAsync(long declaredSizeBytes, CancellationToken ct = default)
        {
            if (_options.StorageQuotaBytes <= 0) return null; // quota disabled

            var used = await _repo.GetUsedStorageBytesAsync(ct);
            if (used + declaredSizeBytes <= _options.StorageQuotaBytes) return null;

            var remaining = Math.Max(0, _options.StorageQuotaBytes - used);
            return new UploadValidationError(409, UploadValidationError.StorageQuotaExceeded,
                $"Storage quota exceeded: {Describe(remaining)} of the {Describe(_options.StorageQuotaBytes)} " +
                $"quota remains and this upload declares {Describe(declaredSizeBytes)}.");
        }

        /// <summary>Byte count as something a creator can read in an error toast.</summary>
        private static string Describe(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024d / 1024d / 1024d:0.##} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / 1024d / 1024d:0.##} MB";
            if (bytes >= 1024) return $"{bytes / 1024d:0.##} KB";
            return $"{bytes} B";
        }
    }
}
