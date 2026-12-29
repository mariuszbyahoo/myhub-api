using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Processing;

namespace MyHub.VideoHosting.Tests.Processing
{
    // Admission control for the upload path: what a presign is allowed to hand a signed PUT URL for.
    // The integration tests drive the same rules through the real endpoints; these pin the rules
    // themselves, including the configurability the deploy side relies on.
    public class UploadValidatorTests
    {
        private const long OneGb = 1024L * 1024 * 1024;

        private static UploadValidator Sut(UploadValidationOptions? options = null, long usedBytes = 0)
            => new(options ?? new UploadValidationOptions(), new FakeRepo(usedBytes));

        [Theory]
        [InlineData("movie.mp4", "video/mp4")]
        [InlineData("MOVIE.MP4", "VIDEO/MP4")]                 // case-insensitive on both sides
        [InlineData("clip.mov", "video/quicktime")]
        [InlineData("clip.mkv", "video/x-matroska")]
        [InlineData("clip.webm", "video/webm")]
        [InlineData("clip.avi", "video/x-msvideo")]
        [InlineData("clip.m4v", "video/x-m4v")]
        [InlineData("clip.mp4", "video/mp4; codecs=avc1")]     // parameters are not part of the media type
        public void Admits_the_default_video_types(string fileName, string contentType)
            => Assert.Null(Sut().ValidateFile(fileName, contentType, 5 * OneGb));

        [Theory]
        [InlineData("payload.exe")]
        [InlineData("archive.zip")]
        [InlineData("movie.mp4.exe")]   // only the LAST extension counts
        [InlineData("noextension")]
        public void Refuses_an_extension_outside_the_allowlist(string fileName)
        {
            var error = Sut().ValidateFile(fileName, "video/mp4", OneGb);
            Assert.Equal(UploadValidationError.ExtensionNotAllowed, error?.Code);
            Assert.Equal(400, error?.StatusCode);
        }

        [Theory]
        [InlineData("application/zip")]
        [InlineData("application/octet-stream")] // deliberately NOT allowed: it is "I declare nothing"
        [InlineData("text/html")]
        [InlineData("")]
        public void Refuses_a_content_type_outside_the_allowlist(string contentType)
        {
            var error = Sut().ValidateFile("movie.mp4", contentType, OneGb);
            Assert.Equal(UploadValidationError.ContentTypeNotAllowed, error?.Code);
            Assert.Equal(400, error?.StatusCode);
        }

        [Fact]
        public void Skips_the_content_type_check_when_none_is_declared()
            // The /complete path: the object already sits in R2 under the type presign signed for it.
            => Assert.Null(Sut().ValidateFile("movie.mp4", contentType: null, OneGb));

        [Theory]
        [InlineData(null)]
        [InlineData(0L)]
        [InlineData(-1L)]
        public void Requires_a_declared_size(long? declared)
        {
            // Without it neither the cap nor the quota can be enforced — the bytes never pass the API.
            var error = Sut().ValidateFile("movie.mp4", "video/mp4", declared);
            Assert.Equal(UploadValidationError.SizeRequired, error?.Code);
            Assert.Equal(400, error?.StatusCode);
        }

        [Fact]
        public void Refuses_a_file_over_the_per_file_cap_with_413()
        {
            var error = Sut().ValidateFile("movie.mp4", "video/mp4", UploadValidationOptions.DefaultMaxFileSizeBytes + 1);
            Assert.Equal(UploadValidationError.FileTooLarge, error?.Code);
            Assert.Equal(413, error?.StatusCode);
        }

        [Fact]
        public void Admits_a_file_exactly_at_the_cap()
            => Assert.Null(Sut().ValidateFile("movie.mp4", "video/mp4", UploadValidationOptions.DefaultMaxFileSizeBytes));

        [Fact]
        public void A_non_positive_cap_disables_the_per_file_limit()
        {
            var options = new UploadValidationOptions { MaxFileSizeBytes = 0 };
            Assert.Null(Sut(options).ValidateFile("movie.mp4", "video/mp4", 900 * OneGb));
        }

        [Fact]
        public void Honours_a_configured_extension_allowlist()
        {
            var options = new UploadValidationOptions { AllowedExtensions = ".mxf, mp4" }; // dots + spaces tolerated
            Assert.Null(Sut(options).ValidateFile("broadcast.mxf", "video/mp4", OneGb));
            Assert.Equal(UploadValidationError.ExtensionNotAllowed,
                Sut(options).ValidateFile("clip.mkv", "video/mp4", OneGb)?.Code);
        }

        [Theory]
        [InlineData("poster.jpg", "image/jpeg", null)]
        [InlineData("poster.png", "image/png", null)]
        [InlineData("poster.webp", "image/webp", null)]
        [InlineData(null, null, null)]                                   // the poster is optional
        [InlineData("poster.svg", "image/jpeg", UploadValidationError.ThumbnailExtensionNotAllowed)]
        [InlineData("poster.jpg", "text/html", UploadValidationError.ThumbnailContentTypeNotAllowed)]
        public void Applies_the_poster_allowlist(string? fileName, string? contentType, string? expectedCode)
            => Assert.Equal(expectedCode, Sut().ValidateThumbnail(fileName, contentType)?.Code);

        [Fact]
        public async Task Admits_an_upload_that_still_fits_the_quota()
        {
            var options = new UploadValidationOptions { StorageQuotaBytes = 10 * OneGb };
            Assert.Null(await Sut(options, usedBytes: 9 * OneGb).ValidateQuotaAsync(OneGb)); // exactly full
        }

        [Fact]
        public async Task Refuses_an_upload_that_would_breach_the_quota_with_409()
        {
            var options = new UploadValidationOptions { StorageQuotaBytes = 10 * OneGb };
            var error = await Sut(options, usedBytes: 9 * OneGb).ValidateQuotaAsync(OneGb + 1);
            Assert.Equal(UploadValidationError.StorageQuotaExceeded, error?.Code);
            Assert.Equal(409, error?.StatusCode);
        }

        [Fact]
        public async Task A_non_positive_quota_is_unlimited()
        {
            var options = new UploadValidationOptions { StorageQuotaBytes = 0 };
            Assert.Null(await Sut(options, usedBytes: 900 * OneGb).ValidateQuotaAsync(500 * OneGb));
        }

        private sealed class FakeRepo : IProcessingRepository
        {
            private readonly long _used;
            public FakeRepo(long used) => _used = used;

            public Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default) => Task.FromResult(_used);

            public Task<ProcessingJob> CreateAsync(ProcessingJob job) => throw new NotImplementedException();
            public Task<ProcessingJob?> GetAsync(Guid id) => throw new NotImplementedException();
            public Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null) => throw new NotImplementedException();
            public Task SetProgressAsync(Guid id, int percent) => throw new NotImplementedException();
            public Task MarkCompletedAsync(Guid id, Guid videoMetadataId) => throw new NotImplementedException();
            public Task<List<ProcessingJob>> GetInterruptedAsync() => throw new NotImplementedException();
        }
    }
}
