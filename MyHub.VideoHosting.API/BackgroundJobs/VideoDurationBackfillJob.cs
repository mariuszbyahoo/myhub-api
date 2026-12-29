using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace MyHub.VideoHosting.API.BackgroundJobs
{
    /// <summary>
    /// One-off backfill of VideoMetadata.DurationSeconds for videos transcoded before the column existed
    /// (KAN-157). MANUAL trigger only — enqueued by the admin endpoint POST /Processing/duration-backfill,
    /// never on startup.
    ///
    /// Idempotent and safe to re-run: it only ever touches rows whose DurationSeconds IS NULL and that have
    /// a finished HLS ladder, so a second run over a fully backfilled library selects nothing and writes
    /// nothing. Each row is probed once, cheapest source first:
    ///   1. the HLS media playlist of the lowest rung (a few KB): the sum of its #EXTINF durations;
    ///   2. otherwise the retained upload source (sources/{jobId}/source.*), downloaded to temp and ffprobe'd.
    /// A row neither source can resolve stays NULL (counted as unresolved) and is retried by the next run.
    /// Rows are processed one at a time, so at most one ffprobe runs per backfill — no extra load beyond the
    /// KAN-112 thread cap. Each row is saved on its own so an interrupted run keeps the progress it made.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    public class VideoDurationBackfillJob
    {
        private readonly AppDbContext _db;
        private readonly IVideoStorageProviderResolver _storage;
        private readonly IVideoDurationProbe _probe;
        private readonly IConfiguration _config;
        private readonly ILogger<VideoDurationBackfillJob> _logger;

        public VideoDurationBackfillJob(AppDbContext db, IVideoStorageProviderResolver storage, IVideoDurationProbe probe,
            IConfiguration config, ILogger<VideoDurationBackfillJob> logger)
        {
            _db = db;
            _storage = storage;
            _probe = probe;
            _config = config;
            _logger = logger;
        }

        public sealed record Result(int Candidates, int FromPlaylist, int FromSource, int Unresolved);

        public async Task<Result> ExecuteAsync(CancellationToken ct)
        {
            var candidates = await _db.VideosMetadata
                .Where(v => v.DurationSeconds == null && v.HlsMasterPlaylistPath != null)
                .OrderBy(v => v.CreatedOn)
                .ToListAsync(ct);
            _logger.LogInformation("Duration backfill: {Count} video(s) without DurationSeconds", candidates.Count);

            // Both 2D and VR HLS (and their sources) live in R2 — the same provider the transcode job uses.
            var provider = _storage.Resolve(VideoFormat.TwoD);
            int fromPlaylist = 0, fromSource = 0, unresolved = 0;

            foreach (var video in candidates)
            {
                ct.ThrowIfCancellationRequested();
                int? duration = null;
                try
                {
                    duration = await FromPlaylistAsync(provider, video, ct);
                    if (duration != null) fromPlaylist++;
                    else
                    {
                        duration = await FromSourceAsync(provider, video, ct);
                        if (duration != null) fromSource++;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // One unreadable video must not stop the rest; it stays NULL for the next run.
                    _logger.LogWarning(ex, "Duration backfill: probing video {VideoId} failed", video.Id);
                }

                if (duration == null)
                {
                    unresolved++;
                    _logger.LogWarning("Duration backfill: no duration for video {VideoId} (job {JobId}); left NULL", video.Id, video.JobId);
                    continue;
                }
                video.DurationSeconds = duration;
                await _db.SaveChangesAsync(ct);
            }

            var result = new Result(candidates.Count, fromPlaylist, fromSource, unresolved);
            _logger.LogInformation("Duration backfill done: {Candidates} candidate(s), {FromPlaylist} from HLS playlist, " +
                "{FromSource} from source, {Unresolved} unresolved", result.Candidates, result.FromPlaylist, result.FromSource, result.Unresolved);
            return result;
        }

        // The lowest rung's media playlist: AvailableQualities holds storage-relative variant paths.
        private async Task<int?> FromPlaylistAsync(IVideoStorageProvider provider, VideoMetadata video, CancellationToken ct)
        {
            var variant = LowestVariantPath(video.AvailableQualities);
            if (variant == null || !await provider.ExistsAsync(variant, ct)) return null;
            await using var stream = await provider.DownloadAsync(variant, ct);
            using var reader = new StreamReader(stream);
            return _probe.FromHlsMediaPlaylist(await reader.ReadToEndAsync(ct));
        }

        // "{"360p":"videos/{jobId}/v0/index.m3u8", ...}" -> the path of the smallest height.
        internal static string? LowestVariantPath(string? availableQualities)
        {
            if (string.IsNullOrWhiteSpace(availableQualities)) return null;
            Dictionary<string, string>? map;
            try { map = JsonSerializer.Deserialize<Dictionary<string, string>>(availableQualities); }
            catch (JsonException) { return null; }
            if (map == null || map.Count == 0) return null;
            return map
                .OrderBy(kv => int.TryParse(kv.Key.TrimEnd('p', 'P'), out var h) ? h : int.MaxValue)
                .Select(kv => kv.Value)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        }

        private async Task<int?> FromSourceAsync(IVideoStorageProvider provider, VideoMetadata video, CancellationToken ct)
        {
            if (video.JobId is not { } jobId) return null;
            var sourcePath = await _db.ProcessingJobs.AsNoTracking()
                .Where(j => j.Id == jobId).Select(j => j.SourceStoragePath).FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(sourcePath) || !await provider.ExistsAsync(sourcePath, ct)) return null;

            var tempDir = Path.Combine(GetTempBase(), "duration-backfill-" + Guid.NewGuid().ToString("N"));
            var ext = Path.GetExtension(sourcePath) is { Length: > 0 } e ? e : ".mp4";
            var local = Path.Combine(tempDir, "source" + ext);
            try
            {
                Directory.CreateDirectory(tempDir);
                await using (var src = await provider.DownloadAsync(sourcePath, ct))
                await using (var fs = File.Create(local))
                    await src.CopyToAsync(fs, ct);
                return await _probe.ProbeFileAsync(local, ct);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Duration backfill: temp cleanup failed for {Dir}", tempDir); }
            }
        }

        private string GetTempBase() => _config["ProcessingTempDir"] is { Length: > 0 } t
            ? t : Path.Combine(Path.GetTempPath(), "myhub-processing");
    }
}
