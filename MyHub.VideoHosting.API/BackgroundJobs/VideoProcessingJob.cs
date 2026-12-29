using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Processing;
using Hangfire;
using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace MyHub.VideoHosting.API.BackgroundJobs
{
    /// <summary>
    /// Transcodes an uploaded source video into an adaptive 2D HLS ladder and uploads it to the
    /// storage provider selected by the video-type declaration (2D -> Cloudflare R2). VR is routed
    /// to its (stub) path and does not run the 2D ladder. Orchestrated by Hangfire; interrupted
    /// jobs are re-enqueued by ProcessingRecoveryService. The ffmpeg ladder itself lives in
    /// IHlsLadderTranscoder (independently testable).
    /// </summary>
    // One guarded retry. A transient failure (e.g. a mux hiccup after the encode completed) otherwise
    // silently loses a good video until a human re-uploads it. On failure we retry ONCE, but only if the
    // source still exists in R2 (transient); if the source is gone that's the genuinely-unrecoverable
    // path and we don't waste a retry. Crucially the orphaned-source cleanup is deferred to the TERMINAL
    // attempt (see HandleTranscodeFailureAsync) so a retry never races the delete that would remove the
    // very source it needs. WorkerCount=2 keeps the main transient cause (OOM) unlikely.
    [AutomaticRetry(Attempts = MaxTranscodeRetries, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public class VideoProcessingJob
    {
        // Keep in sync with the AutomaticRetry attribute above: the number of RE-tries after the first run.
        private const int MaxTranscodeRetries = 1;

        private readonly IHlsLadderTranscoder _transcoder;
        private readonly IProcessingRepository _repo;
        private readonly IVideoStorageProviderResolver _storage;
        private readonly IThumbnailGenerator _thumbnails;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _config;
        private readonly ITranscodeFailureHandler _failureHandler;
        private readonly ILogger<VideoProcessingJob> _logger;

        public VideoProcessingJob(IHlsLadderTranscoder transcoder, IProcessingRepository repo,
            IVideoStorageProviderResolver storage, IThumbnailGenerator thumbnails,
            IServiceScopeFactory scopeFactory, IConfiguration config,
            ITranscodeFailureHandler failureHandler, ILogger<VideoProcessingJob> logger)
        {
            _transcoder = transcoder;
            _repo = repo;
            _storage = storage;
            _thumbnails = thumbnails;
            _scopeFactory = scopeFactory;
            _config = config;
            _failureHandler = failureHandler;
            _logger = logger;
        }

        // PerformContext is injected by Hangfire (pass null at enqueue time); it carries the current
        // retry count so we can tell a first attempt (retry available) from the terminal one.
        public async Task ExecuteAsync(Guid jobId, CancellationToken ct, PerformContext context = null)
        {
            var job = await _repo.GetAsync(jobId);
            if (job == null) { _logger.LogWarning("ProcessingJob {JobId} not found; skipping.", jobId); return; }

            var tempDir = Path.Combine(GetTempBase(), jobId.ToString());
            var srcExt = Path.GetExtension(job.SourceFileName) is { Length: > 0 } e ? e : ".mp4";
            var sourcePath = Path.Combine(tempDir, "source" + srcExt);
            var outputDir = Path.Combine(tempDir, "output");

            try
            {
                Directory.CreateDirectory(tempDir);
                Directory.CreateDirectory(outputDir);

                await _repo.SetStatusAsync(jobId, ProcessingJobStatus.Processing);
                // Both 2D and VR HLS land in R2 (videos/{jobId}/ — the namespace the media-delivery Worker
                // already serves), so storage is the R2/2D provider regardless of format.
                var provider = _storage.Resolve(VideoFormat.TwoD);

                // 1. Download the uploaded source from storage to a local temp file.
                _logger.LogInformation("Job {JobId}: downloading source {Path} (format {Format})", jobId, job.SourceStoragePath, job.VideoFormat);
                await using (var src = await provider.DownloadAsync(job.SourceStoragePath, ct))
                await using (var fs = File.Create(sourcePath))
                    await src.CopyToAsync(fs, ct);

                // 2. Transcode to an adaptive HLS ladder (no upscaling). VR selects the 360-tuned ladder
                //    (taller rungs up to 8K, full equirectangular frame preserved) inside the transcoder.
                var duration = ParseLengthToSeconds(job.Length);
                var result = await _transcoder.TranscodeAsync(sourcePath, outputDir, ct,
                    onProgress: pct => _repo.SetProgressAsync(jobId, pct),
                    durationSeconds: duration > 0 ? duration : (int?)null,
                    format: job.VideoFormat);
                _logger.LogInformation("Job {JobId}: transcoded ladder {Heights}", jobId, string.Join(",", result.Heights));

                // 3. Upload the HLS output tree to storage under videos/{jobId}/...
                await _repo.SetStatusAsync(jobId, ProcessingJobStatus.Uploading);
                foreach (var file in Directory.EnumerateFiles(outputDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(outputDir, file).Replace('\\', '/');
                    await using var fs = File.OpenRead(file);
                    await provider.UploadAsync($"videos/{jobId}/{rel}", fs, ContentTypeFor(file), ct, fs.Length);
                }

                var masterPath = $"videos/{jobId}/{result.MasterPlaylistRelativePath}";
                var qualities = result.Qualities.ToDictionary(kv => kv.Key, kv => $"videos/{jobId}/{kv.Value}");

                // 3b. Generate the PUBLIC poster at thumbnails/{metadataId}.jpg. Fail-loud: a failure
                // here is logged with the real ffmpeg error, but the video still publishes with an
                // empty ThumbnailName so the client falls back to the CSS gradient poster.
                // The metadata id is keyed by JobId: if an earlier attempt of THIS job already left a
                // VideoMetadata row (only possible from a pre-KAN-188 partial failure — the final write is
                // now atomic), reuse its id so a retry re-targets the same row and the same poster key
                // instead of minting a duplicate.
                var metadataId = await FindExistingMetadataIdAsync(jobId, ct) ?? Guid.NewGuid();
                var thumbnailName = string.Empty;
                try
                {
                    var thumbLocal = Path.Combine(tempDir, "thumb.jpg");
                    if (!string.IsNullOrWhiteSpace(job.ThumbnailFileName))
                    {
                        // Creator uploaded a poster -> download and normalize (re-encode/scale) via ffmpeg.
                        var upExt = Path.GetExtension(job.ThumbnailFileName) is { Length: > 0 } te ? te : ".img";
                        var uploadedLocal = Path.Combine(tempDir, "thumb-src" + upExt);
                        await using (var ts = await provider.DownloadAsync(job.ThumbnailFileName, ct))
                        await using (var tfs = File.Create(uploadedLocal))
                            await ts.CopyToAsync(tfs, ct);
                        await _thumbnails.NormalizeImageAsync(uploadedLocal, thumbLocal, ct);
                    }
                    else
                    {
                        // No poster uploaded -> extract a representative frame from the source video.
                        await _thumbnails.GenerateFromVideoAsync(sourcePath, thumbLocal, duration > 0 ? duration : (int?)null, ct);
                    }
                    await using (var tfs = File.OpenRead(thumbLocal))
                        await provider.UploadAsync($"thumbnails/{metadataId}.jpg", tfs, "image/jpeg", ct, tfs.Length);
                    thumbnailName = $"{metadataId}.jpg";
                    _logger.LogInformation("Job {JobId}: thumbnail uploaded -> thumbnails/{MetadataId}.jpg", jobId, metadataId);
                }
                catch (ProcessTimeoutException ex)
                {
                    // A poster ffmpeg that hit its (short) ceiling is deliberately NOT terminal, unlike the
                    // encode timeout handled below: the ladder is already transcoded and uploaded, and a
                    // missing poster degrades to the CSS gradient. Failing the job here would throw away a
                    // finished transcode over a decoration. Warning, not Error — the video still publishes —
                    // but it carries the identifiers needed to find the offending input.
                    _logger.LogWarning(ex, "Job {JobId}: thumbnail ffmpeg exceeded its {Timeout} ceiling and was " +
                        "killed (source blob '{Source}', metadata {MetadataId}); publishing video without a poster",
                        jobId, ex.Timeout, job.SourceStoragePath, metadataId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Job {JobId}: thumbnail generation failed; publishing video without a poster", jobId);
                }

                // 4. Persist VideoMetadata and complete the job ATOMICALLY (KAN-188). Both writes go through
                //    ONE DbContext and ONE SaveChangesAsync, which EF wraps in a single database transaction:
                //    either the metadata row exists AND the job is Completed, or neither changed. The job stays
                //    Processing/Uploading on failure, so Hangfire's retry / ProcessingRecoveryService re-runs it
                //    exactly as before. The metadata write is additionally idempotent by JobId (upsert), so a
                //    re-run over a row left by a pre-fix partial failure updates that row instead of
                //    inserting a second one.
                using (var scope = _scopeFactory.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var meta = await db.VideosMetadata.FirstOrDefaultAsync(m => m.Id == metadataId, ct);
                    if (meta == null)
                    {
                        meta = new VideoMetadata { Id = metadataId };
                        db.VideosMetadata.Add(meta);
                    }
                    ApplyMetadata(meta, job, jobId, thumbnailName, masterPath, qualities);
                    // KAN-157: ffprobe'd duration. A retry whose probe came back empty keeps a value an
                    // earlier attempt already stored rather than wiping it.
                    meta.DurationSeconds = result.DurationSeconds ?? meta.DurationSeconds;

                    var jobRow = await db.ProcessingJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
                    if (jobRow != null)
                    {
                        jobRow.Status = ProcessingJobStatus.Completed;
                        jobRow.VideoMetadataId = metadataId;
                        jobRow.CompletedAt = DateTimeOffset.UtcNow;
                        jobRow.ProgressPercent = 100;
                    }
                    await db.SaveChangesAsync(ct);
                }

                _logger.LogInformation("Job {JobId}: completed -> {Master}", jobId, masterPath);

                // SOURCE RETENTION (deliberate, not accidental). The uploaded source (sources/{jobId}/source.*)
                // is the irreplaceable master and is KEPT by default so the ladder can be re-transcoded later
                // (a new rung, an AV1/HEVC codec, a segment-setting change) without asking the creator to
                // re-upload. Cost is negligible on R2 — no egress, $0.015/GB-month — so ~100 sources @150 MB
                // (~15 GB) is ~$0.22/month, ~1000 is ~$2.25/month; the HLS ladder we MUST keep dwarfs it. It
                // does grow unbounded per upload, so set Storage:RetainSourceAfterTranscode=false to delete
                // the source on success and keep only the HLS delivery tree.
                if (!_config.GetValue("Storage:RetainSourceAfterTranscode", true))
                {
                    await TryBestEffortDeleteAsync(provider, job.SourceStoragePath, jobId, ct);
                    await TryBestEffortDeleteAsync(provider, job.ThumbnailFileName, jobId, ct); // uploaded poster source
                    _logger.LogInformation("Job {JobId}: source retention disabled — source deleted after transcode.", jobId);
                }
            }
            catch (ProcessTimeoutException ex)
            {
                // A hung ffmpeg/ffprobe is NOT transient: the same bad input would hang the retry for
                // another full timeout, tying up one of the two workers twice over — the exact starvation
                // the ceiling exists to prevent. So a timeout is terminal on the first attempt
                // (attemptsLeft: false), which marks the job Failed and cleans up the orphaned source.
                // The film/blob identifiers go into the stored message so the failure is actionable.
                var reason = $"{ex.Message} Job {jobId}, source blob '{job.SourceStoragePath}'.";
                _logger.LogError(ex, "Job {JobId}: transcode timed out on source {Source} — failing terminally " +
                    "(no retry: a retry would hang the worker again)", jobId, job.SourceStoragePath);
                await _failureHandler.HandleAsync(job, jobId, attemptsLeft: false,
                    _storage.Resolve(VideoFormat.TwoD), reason, ct);
                // Not rethrown: the job is already finalised as Failed, and Hangfire's own retry must not
                // re-enqueue it. The finally below still removes the temp tree.
            }
            catch (NonRetryableTranscodeException ex)
            {
                // Deterministic ffmpeg failure (encoder cannot open for this source's pix_fmt/codec, unknown
                // encoder, unparseable input): a retry fails identically and only burns CPU. Terminal on the
                // first attempt, exactly like the timeout above; the message already names the source
                // codec/pix_fmt. Not rethrown, so the AutomaticRetry filter never sees it.
                var reason = $"{ex.Message} Job {jobId}, source blob '{job.SourceStoragePath}'.";
                _logger.LogError(ex, "Job {JobId}: transcode failed deterministically on source {Source} — failing " +
                    "terminally (no retry: the same input fails the same way)", jobId, job.SourceStoragePath);
                await _failureHandler.HandleAsync(job, jobId, attemptsLeft: false,
                    _storage.Resolve(VideoFormat.TwoD), reason, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job {JobId} failed", jobId);
                // RetryCount is 0 on the first run and increments before each Hangfire retry, so
                // "retries done < MaxTranscodeRetries" means an attempt still remains.
                var retriesDone = context?.GetJobParameter<int>("RetryCount") ?? 0;
                var attemptsLeft = retriesDone < MaxTranscodeRetries;
                var provider = _storage.Resolve(VideoFormat.TwoD);
                var shouldRetry = await _failureHandler.HandleAsync(job, jobId, attemptsLeft, provider, ex.Message, ct);
                if (shouldRetry) throw; // rethrow so Hangfire re-enqueues against the still-present source
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Job {JobId}: temp cleanup failed", jobId); }
            }
        }

        // Id of a VideoMetadata row an earlier attempt of this job already wrote (oldest first), or null.
        private async Task<Guid?> FindExistingMetadataIdAsync(Guid jobId, CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VideosMetadata.AsNoTracking()
                .Where(m => m.JobId == jobId)
                .OrderBy(m => m.CreatedOn)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(ct);
        }

        // Writes every job-derived field, so the same call serves the first insert and a retry's update.
        private static void ApplyMetadata(VideoMetadata meta, ProcessingJob job, Guid jobId, string thumbnailName,
            string masterPath, Dictionary<string, string> qualities)
        {
            meta.Name = job.Title;
            meta.Description = job.Description;
            meta.Length = job.Length;
            meta.ThumbnailName = thumbnailName;
            // BlobUrl holds the master playlist reference; the public CDN/Worker base
            // URL is wired in Phase 5, so store the storage-relative master path for now.
            meta.BlobUrl = masterPath;
            meta.JobId = jobId; // explicit metadataId -> jobId mapping; R2 keys live under videos/{jobId}/
            // Authoritative public flag, derived from the upload's tier choice. IncludedInSubscription
            // defaults true (gated uploads land in the subscription until an admin changes it).
            meta.IsPublic = string.Equals(job.VideoType?.Trim(), "Free", StringComparison.OrdinalIgnoreCase);
            if (meta.CreatedOn == default) meta.CreatedOn = DateTimeOffset.UtcNow;
            meta.HlsMasterPlaylistPath = masterPath;
            meta.AvailableQualities = JsonSerializer.Serialize(qualities);
            meta.VideoFormat = job.VideoFormat;
            meta.OwnerId = job.UploaderId;
            // VR descriptor fields carried from the upload (null for 2D).
            meta.Is3d = job.Is3d;
            meta.StereoMode = job.StereoMode;
            meta.ScreenType = job.ScreenType;
        }

        // Best-effort deletion (never rethrows) — used only when source retention is disabled; a cleanup
        // failure must not fail an otherwise-successful transcode.
        private async Task TryBestEffortDeleteAsync(IVideoStorageProvider provider, string? path, Guid jobId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { await provider.DeleteAsync(path, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Job {JobId}: best-effort delete of {Path} failed", jobId, path); }
        }

        private static string ContentTypeFor(string file) => Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".m3u8" => "application/vnd.apple.mpegurl",
            ".ts" => "video/mp2t",
            _ => "application/octet-stream"
        };

        private static int ParseLengthToSeconds(string length)
        {
            if (string.IsNullOrWhiteSpace(length)) return 0;
            var parts = length.Split(':');
            try
            {
                return parts.Length switch
                {
                    3 => int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + int.Parse(parts[2]),
                    2 => int.Parse(parts[0]) * 60 + int.Parse(parts[1]),
                    _ => 0
                };
            }
            catch { return 0; }
        }

        private string GetTempBase() => _config["ProcessingTempDir"] is { Length: > 0 } t
            ? t : Path.Combine(Path.GetTempPath(), "myhub-processing");
    }
}
