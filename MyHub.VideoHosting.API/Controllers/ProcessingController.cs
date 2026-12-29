using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Processing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Upload-time entry to the transcode pipeline. Accepts a source video plus the video-type
    /// (2D/VR) declaration, stores the source via the routed provider, and enqueues a Hangfire
    /// transcode job. 2D -> Cloudflare R2 HLS ladder; VR -> stub path.
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    [RequireSpaOrigin]
    public class ProcessingController : ControllerBase
    {
        private readonly IProcessingRepository _repo;
        private readonly IVideoStorageProviderResolver _storage;
        private readonly IThumbnailGenerator _thumbnails;
        private readonly AppDbContext _db;
        private readonly ILogger<ProcessingController> _logger;
        private readonly IUploadValidator _uploads;

        private readonly IBackgroundJobClient _jobs;
        private readonly ICreatorRepository _creators;
        private readonly IAuthorizationService _authorization;

        public ProcessingController(IProcessingRepository repo, IVideoStorageProviderResolver storage,
            IThumbnailGenerator thumbnails, AppDbContext db, ILogger<ProcessingController> logger,
            IBackgroundJobClient jobs, IUploadValidator uploads, ICreatorRepository creators,
            IAuthorizationService authorization)
        {
            _repo = repo;
            _storage = storage;
            _thumbnails = thumbnails;
            _db = db;
            _logger = logger;
            _jobs = jobs;
            _uploads = uploads;
            _creators = creators;
            _authorization = authorization;
        }

        // The uploader becomes the film's owner (VideoProcessingJob copies UploaderId -> VideoMetadata.OwnerId).
        // ALWAYS the authenticated caller's id, resolved to the exact AspNetUsers.Id so the OwnerId FK holds —
        // never a client-supplied value. (Was FindFirst("sub") ?? Identity.Name: JwtBearer maps "sub" away, so
        // the stac path stored NULL and the cookie path stored the user NAME.)
        private Task<string?> UploaderIdAsync() => _creators.ResolveUserIdAsync(RoleClaims.UserId(User));

        /// <summary>
        /// A rejected upload, rendered the way the whole upload path renders them: the validator's own
        /// 4xx status plus { code, message } — the code is stable and machine-readable so the SPA can
        /// branch on it, the message is what the creator sees.
        /// </summary>
        private IActionResult UploadRejected(UploadValidationError error)
        {
            _logger.LogInformation("Upload rejected at admission: {Code} ({Status})", error.Code, error.StatusCode);
            return StatusCode(error.StatusCode, new { code = error.Code, message = error.Message });
        }

        // DEPRECATED: the through-API multipart upload spools the whole file to the API (2 GB ceiling).
        // Prefer presign + complete (below) for direct-to-R2. Kept intact for now.
        [HttpPost("upload")]
        // Creator gate uses the Identity application cookie (bootstrapped from stac by
        // /auth/isAuthenticated). Scheme pinned explicitly.
        [Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = RoleNames.FilmManagers)]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> Upload(
            // IFormFile binds from the multipart form WITHOUT an explicit [FromForm] — and the explicit
            // attribute on IFormFile made Swashbuckle throw (breaking the whole OpenAPI doc). Dropping it
            // is behavior-preserving (still bound from form-data) and lets the REST reference generate.
            IFormFile file,
            [FromForm] string title,
            [FromForm] string description,
            [FromForm] string? length,
            [FromForm] string? videoType,
            [FromForm] string? videoFormat,
            IFormFile? thumbnail,
            [FromForm] string? stereoMode,
            [FromForm] string? screenType,
            [FromForm] bool? is3d,
            CancellationToken ct)
        {
            if (file == null || file.Length == 0) return BadRequest("No file uploaded.");

            // Same admission rules as the presigned path — here the size is a fact (the bytes are in the
            // request), not a declaration. Runs before anything touches storage.
            var uploadRejection = _uploads.ValidateFile(file.FileName, file.ContentType, file.Length)
                                  ?? await _uploads.ValidateQuotaAsync(file.Length, ct);
            if (uploadRejection != null) return UploadRejected(uploadRejection);

            var format = ParseFormat(videoFormat);
            var jobId = Guid.NewGuid();
            var ext = Path.GetExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
            var sourceStoragePath = $"sources/{jobId}/source{ext}";

            // Optional creator-supplied poster. Validate before we touch storage so a bad image
            // rejects the whole request rather than half-creating a job. jpg/png/webp only, <=5MB.
            string? thumbStoragePath = null;
            if (thumbnail is { Length: > 0 })
            {
                if (thumbnail.Length > 5 * 1024 * 1024)
                    return BadRequest("Thumbnail must be 5MB or smaller.");
                var thumbRejection = _uploads.ValidateThumbnail(thumbnail.FileName, thumbnail.ContentType);
                if (thumbRejection != null) return UploadRejected(thumbRejection);
                var thumbExt = (Path.GetExtension(thumbnail.FileName) ?? string.Empty).ToLowerInvariant();
                thumbStoragePath = $"sources/{jobId}/thumb{thumbExt}";
            }

            // Stream the source to R2. Both 2D and VR deliver HLS from R2 (videos/{jobId}/ — the namespace
            // the media-delivery Worker serves), so the source also goes to the R2/2D provider regardless
            // of format (the VR ladder is selected later, in the transcode job).
            var provider = _storage.Resolve(VideoFormat.TwoD);
            await using (var stream = file.OpenReadStream())
                await provider.UploadAsync(sourceStoragePath, stream, file.ContentType ?? "video/mp4", ct, file.Length);

            // Park the uploaded poster next to the source; the transcode job normalizes it via ffmpeg.
            if (thumbStoragePath != null)
                await using (var tstream = thumbnail!.OpenReadStream())
                    await provider.UploadAsync(thumbStoragePath, tstream, thumbnail.ContentType ?? "image/jpeg", ct, thumbnail.Length);

            var uploaderId = await UploaderIdAsync();
            await _repo.CreateAsync(new ProcessingJob
            {
                Id = jobId,
                SourceFileName = file.FileName,
                SourceStoragePath = sourceStoragePath,
                Status = ProcessingJobStatus.Queued,
                Title = title ?? string.Empty,
                Description = description ?? string.Empty,
                Length = length ?? string.Empty,
                VideoType = string.IsNullOrWhiteSpace(videoType) ? "Premium" : videoType,
                VideoFormat = format,
                UploaderId = uploaderId,
                SizeBytes = file.Length,
                ThumbnailFileName = thumbStoragePath,
                // VR descriptor fields (null for 2D; a VR upload that omits is3d defaults to stereoscopic).
                Is3d = format == VideoFormat.VR ? (is3d ?? true) : is3d,
                StereoMode = stereoMode,
                ScreenType = screenType
            });

            // null PerformContext placeholder — Hangfire substitutes the real context at run time.
            BackgroundJob.Enqueue<VideoProcessingJob>(j => j.ExecuteAsync(jobId, CancellationToken.None, null));
            _logger.LogInformation("Enqueued transcode job {JobId} ({Format})", jobId, format);

            return Ok(new { jobId, status = ProcessingJobStatus.Queued.ToString(), videoFormat = format.ToString() });
        }

        // ── Presigned direct-to-R2 upload (presign + complete) ───────────────────────────────────────────
        // Splits the through-API multipart /upload (above, kept/deprecated) so the file never transits the
        // API: the server picks the R2 key and hands back a presigned PUT URL; the client uploads straight
        // to R2; /complete then enqueues the transcode for that key. This lifts the 2 GB through-API ceiling.
        // JwtBearer(stac) scheme (the SPA's primary credential) so it's the same identity model as the rest
        // of the JSON API. ⚠ ClientApp follow-up: call presign -> PUT to R2 -> complete.

        [HttpPost("presign")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> Presign([FromBody] PresignUploadRequestDto dto, CancellationToken ct)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.FileName)) return BadRequest("fileName is required");

            // Admission control BEFORE a signed PUT URL exists: an unvalidated presign is an unbounded
            // write of any file type into the tenant's bucket, and nothing downstream can take it back.
            var contentType = string.IsNullOrWhiteSpace(dto.ContentType) ? "video/mp4" : dto.ContentType;
            var thumbnailContentType = string.IsNullOrWhiteSpace(dto.ThumbnailContentType) ? "image/jpeg" : dto.ThumbnailContentType;
            var rejection = _uploads.ValidateFile(dto.FileName, contentType, dto.SizeBytes)
                            ?? _uploads.ValidateThumbnail(dto.ThumbnailFileName, thumbnailContentType)
                            ?? await _uploads.ValidateQuotaAsync(dto.SizeBytes!.Value, ct);
            if (rejection != null) return UploadRejected(rejection);

            var format = ParseFormat(dto.VideoFormat);
            var jobId = Guid.NewGuid();
            var ext = Path.GetExtension(dto.FileName);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
            var key = $"sources/{jobId}/source{ext}"; // SERVER chooses the key; the client never does
            // Both 2D and VR sources live in R2 (the VR ladder reads the source from R2 in the transcode
            // job), so presign against the R2/2D provider regardless of format — the VR provider is a
            // throwing stub, matching the /upload path which also stores the source to R2 for VR.
            var provider = _storage.Resolve(VideoFormat.TwoD);
            var url = provider.CreatePresignedPutUrl(key, contentType, TimeSpan.FromMinutes(60));
            var resp = new PresignUploadResponseDto { JobId = jobId, Key = key, Url = url, VideoFormat = format.ToString() };
            // Optional poster: presign a SECOND PUT so the thumbnail also rides direct-to-R2 (next to the
            // source, the same key /upload used). The transcode job normalizes it; absent it, the job
            // auto-generates a poster from a video frame.
            if (!string.IsNullOrWhiteSpace(dto.ThumbnailFileName))
            {
                var thumbExt = Path.GetExtension(dto.ThumbnailFileName);
                if (string.IsNullOrWhiteSpace(thumbExt)) thumbExt = ".jpg";
                var thumbKey = $"sources/{jobId}/thumb{thumbExt}";
                resp.ThumbnailKey = thumbKey;
                resp.ThumbnailUrl = provider.CreatePresignedPutUrl(thumbKey, thumbnailContentType, TimeSpan.FromMinutes(60));
            }
            return Ok(resp);
        }

        [HttpPost("complete")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> CompleteUpload([FromBody] CompleteUploadRequestDto dto, CancellationToken ct)
        {
            if (dto == null || dto.JobId == Guid.Empty || string.IsNullOrWhiteSpace(dto.Key))
                return BadRequest("jobId and key are required");
            // Guard the key shape: complete may only finish a source THIS server presigned (sources/{jobId}/…),
            // never an arbitrary caller-supplied key.
            if (!dto.Key.StartsWith($"sources/{dto.JobId}/", StringComparison.Ordinal))
                return BadRequest("key does not match jobId");
            // Same guard for the poster key: only a source THIS server presigned (sources/{jobId}/…).
            if (!string.IsNullOrWhiteSpace(dto.ThumbnailKey) && !dto.ThumbnailKey.StartsWith($"sources/{dto.JobId}/", StringComparison.Ordinal))
                return BadRequest("thumbnailKey does not match jobId");

            // Re-run admission here, against the SERVER-chosen key rather than the client's file name, so
            // a caller that never went through /presign cannot smuggle a job past the allowlist and the
            // caps. The declared size is what the quota accounting is built from, so it is required.
            // (No content type is declared at this stage — the object already sits in R2 under the type
            // presign signed for it — so the extension allowlist is what governs here.)
            var rejection = _uploads.ValidateFile(dto.Key, contentType: null, dto.SizeBytes)
                            ?? _uploads.ValidateThumbnail(dto.ThumbnailKey, contentType: null)
                            ?? await _uploads.ValidateQuotaAsync(dto.SizeBytes!.Value, ct);
            if (rejection != null) return UploadRejected(rejection);

            var format = ParseFormat(dto.VideoFormat);
            var uploaderId = await UploaderIdAsync();
            await _repo.CreateAsync(new ProcessingJob
            {
                Id = dto.JobId,
                SourceFileName = dto.FileName ?? string.Empty,
                SourceStoragePath = dto.Key,
                Status = ProcessingJobStatus.Queued,
                Title = dto.Title ?? string.Empty,
                Description = dto.Description ?? string.Empty,
                Length = dto.Length ?? string.Empty,
                VideoType = string.IsNullOrWhiteSpace(dto.VideoType) ? "Premium" : dto.VideoType,
                VideoFormat = format,
                UploaderId = uploaderId,
                SizeBytes = dto.SizeBytes,
                ThumbnailFileName = string.IsNullOrWhiteSpace(dto.ThumbnailKey) ? null : dto.ThumbnailKey,
                // VR descriptor fields, carried the SAME way as /upload (null for 2D; a VR upload that omits
                // is3d defaults to stereoscopic). JobId rides via Id -> the transcode job sets VideoMetadata.JobId.
                Is3d = format == VideoFormat.VR ? (dto.Is3d ?? true) : dto.Is3d,
                StereoMode = dto.StereoMode,
                ScreenType = dto.ScreenType
            });
            _jobs.Enqueue<VideoProcessingJob>(j => j.ExecuteAsync(dto.JobId, CancellationToken.None, null));
            _logger.LogInformation("Enqueued transcode job {JobId} from presigned upload ({Format})", dto.JobId, format);
            return Ok(new { jobId = dto.JobId, status = ProcessingJobStatus.Queued.ToString(), videoFormat = format.ToString() });
        }

        /// <summary>
        /// Replace an existing video's PUBLIC poster. Normalizes the uploaded image via ffmpeg and
        /// overwrites thumbnails/{metadataId}.jpg (the same key the transcode job wrote — keyed by the
        /// METADATA id, NOT the R2 jobId used for video objects). The storage key is stable, so the tile
        /// URL is unchanged; post-replacement freshness is handled by the Worker's short thumbnail max-age.
        /// </summary>
        [HttpPost("thumbnail/{videoId:guid}")]
        [Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> ReplaceThumbnail(Guid videoId, IFormFile thumbnail, CancellationToken ct)
        {
            if (thumbnail == null || thumbnail.Length == 0) return BadRequest("No thumbnail uploaded.");
            if (thumbnail.Length > 5 * 1024 * 1024) return BadRequest("Thumbnail must be 5MB or smaller.");
            var ext = (Path.GetExtension(thumbnail.FileName) ?? string.Empty).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp"))
                return BadRequest("Thumbnail must be a JPG, PNG or WEBP image.");

            var meta = await _db.VideosMetadata.FirstOrDefaultAsync(v => v.Id == videoId, ct);
            if (meta == null) return NotFound();
            // Creator: own films only (admin: any). 403 rather than 404 — film ids are public via the catalog.
            if (!(await _authorization.AuthorizeAsync(User, new FilmOwnership(meta.Id, meta.OwnerId), RoleNames.ManageFilmPolicy)).Succeeded)
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "not_owner", message = "You can only manage your own films." });

            var tempDir = Path.Combine(Path.GetTempPath(), "myhub-thumb", Guid.NewGuid().ToString());
            var inPath = Path.Combine(tempDir, "in" + ext);
            var outPath = Path.Combine(tempDir, "out.jpg");
            try
            {
                Directory.CreateDirectory(tempDir);
                await using (var fs = System.IO.File.Create(inPath))
                    await thumbnail.CopyToAsync(fs, ct);

                // ffmpeg re-encode/normalize (same path the transcode job uses); surfaces the real error.
                await _thumbnails.NormalizeImageAsync(inPath, outPath, ct);

                var provider = _storage.Resolve(VideoFormat.TwoD);
                await using (var fs = System.IO.File.OpenRead(outPath))
                    await provider.UploadAsync($"thumbnails/{videoId}.jpg", fs, "image/jpeg", ct, fs.Length);

                meta.ThumbnailName = $"{videoId}.jpg";
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Replaced thumbnail for video {VideoId}", videoId);
                return Ok(new { thumbnailName = meta.ThumbnailName });
            }
            catch (Exception ex)
            {
                // Fail-loud: log the real ffmpeg/storage error. The existing poster is untouched on failure.
                _logger.LogError(ex, "Failed to replace thumbnail for video {VideoId}", videoId);
                return StatusCode(500, "Thumbnail processing failed.");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Thumbnail temp cleanup failed for {VideoId}", videoId); }
            }
        }

        /// <summary>
        /// KAN-157: enqueue the one-off backfill of VideoMetadata.DurationSeconds for videos transcoded
        /// before the column existed. Admin-only, manual — nothing runs it on startup. Idempotent: it only
        /// touches rows whose DurationSeconds is NULL, so re-triggering it is safe. Returns 202 with the
        /// Hangfire job id; the outcome (counts per source, unresolved rows) is in the API log.
        /// </summary>
        [HttpPost("duration-backfill")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public IActionResult EnqueueDurationBackfill()
        {
            var hangfireJobId = _jobs.Enqueue<VideoDurationBackfillJob>(j => j.ExecuteAsync(CancellationToken.None));
            _logger.LogInformation("Enqueued duration backfill (Hangfire job {HangfireJobId})", hangfireJobId);
            return Accepted(new { hangfireJobId });
        }

        [HttpGet("{jobId:guid}")]
        [Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> GetStatus(Guid jobId)
        {
            var job = await _repo.GetAsync(jobId);
            if (job == null) return NotFound();
            // A creator may follow only their own uploads; admin sees every job.
            if (!RoleClaims.IsAdmin(User) && !string.Equals(job.UploaderId, RoleClaims.UserId(User), StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "not_owner", message = "You can only follow your own uploads." });
            return Ok(new { job.Id, status = job.Status.ToString(), job.ProgressPercent, job.ErrorMessage, job.VideoMetadataId });
        }

        private static VideoFormat ParseFormat(string? videoFormat)
        {
            if (!string.IsNullOrWhiteSpace(videoFormat) &&
                Enum.TryParse<VideoFormat>(videoFormat, ignoreCase: true, out var f))
                return f;
            // Accept common aliases for 2D.
            if (string.Equals(videoFormat, "2d", StringComparison.OrdinalIgnoreCase)) return VideoFormat.TwoD;
            return VideoFormat.TwoD;
        }
    }
}
