using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.API.BackgroundJobs
{
    /// <summary>
    /// One-shot, self-healing backfill of the PUBLIC poster for legacy 2D videos that were transcoded
    /// before the thumbnail feature existed (empty ThumbnailName). Runs once shortly after startup and
    /// is IDEMPOTENT: it only touches videos with no thumbnail, so once every video has one it is a
    /// sub-millisecond no-op on every subsequent boot (safe to re-run).
    ///
    /// ID SPLIT (the gotcha): R2 object keys use the transcode JOB id (sources/{jobId}/..., videos/{jobId}/...),
    /// while VideoMetadata and the thumbnail key use the METADATA id. The source is resolved via
    /// ProcessingJob.SourceStoragePath (exact jobId-keyed path); the poster is written to
    /// thumbnails/{metadataId}.jpg (what BlobsController/the Worker serve). If the retained source is
    /// gone, it falls back to extracting a frame from the first HLS segment (jobId-keyed).
    /// </summary>
    public class ThumbnailBackfillService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IThumbnailGenerator _thumbnails;
        private readonly IVideoStorageProviderResolver _storage;
        private readonly IConfiguration _config;
        private readonly ILogger<ThumbnailBackfillService> _logger;

        public ThumbnailBackfillService(IServiceScopeFactory scopeFactory, IThumbnailGenerator thumbnails,
            IVideoStorageProviderResolver storage, IConfiguration config, ILogger<ThumbnailBackfillService> logger)
        {
            _scopeFactory = scopeFactory;
            _thumbnails = thumbnails;
            _storage = storage;
            _config = config;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Let the app finish warming up; never block startup on ffmpeg/storage work.
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { return; }

            try { await BackfillAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogError(ex, "Thumbnail backfill sweep failed"); }
        }

        private async Task BackfillAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var pending = await db.VideosMetadata
                .Where(v => (v.ThumbnailName == null || v.ThumbnailName == "") && v.HlsMasterPlaylistPath != null)
                .Select(v => new { v.Id, v.Length, v.HlsMasterPlaylistPath })
                .ToListAsync(ct);
            if (pending.Count == 0) return; // idempotent: nothing missing -> no-op

            _logger.LogInformation("Thumbnail backfill: {Count} video(s) missing a poster", pending.Count);
            var provider = _storage.Resolve(VideoFormat.TwoD);

            foreach (var v in pending)
            {
                try { await BackfillOneAsync(db, provider, v.Id, v.Length, v.HlsMasterPlaylistPath!, ct); }
                catch (Exception ex) { _logger.LogError(ex, "Thumbnail backfill failed for {VideoId}", v.Id); }
            }
        }

        private async Task BackfillOneAsync(AppDbContext db, IVideoStorageProvider provider, Guid metadataId,
            string? length, string masterPath, CancellationToken ct)
        {
            var job = await db.ProcessingJobs.FirstOrDefaultAsync(j => j.VideoMetadataId == metadataId, ct);
            var tempDir = Path.Combine(GetTempBase(), "backfill-" + metadataId);
            var outPath = Path.Combine(tempDir, "out.jpg");
            Directory.CreateDirectory(tempDir);
            try
            {
                // Primary: the retained source (jobId-keyed). Fallback: the first HLS segment.
                var src = await TryDownloadSourceAsync(provider, job?.SourceStoragePath, tempDir, ct)
                          ?? await TryDownloadFirstSegmentAsync(provider, masterPath, tempDir, ct);
                if (src == null)
                {
                    _logger.LogWarning("Backfill {VideoId}: neither retained source nor an HLS segment was available", metadataId);
                    return;
                }

                var duration = ParseLengthToSeconds(length);
                // A segment is only a few seconds long, so don't seek by the FULL video's 10% — pass null.
                int? seekDuration = src.Value.IsSegment ? null : (duration > 0 ? duration : (int?)null);
                await _thumbnails.GenerateFromVideoAsync(src.Value.Path, outPath, seekDuration, ct);

                await using (var fs = File.OpenRead(outPath))
                    await provider.UploadAsync($"thumbnails/{metadataId}.jpg", fs, "image/jpeg", ct, fs.Length);

                var meta = await db.VideosMetadata.FirstAsync(m => m.Id == metadataId, ct);
                meta.ThumbnailName = $"{metadataId}.jpg";
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("Backfilled thumbnail for {VideoId} from {Src}", metadataId, src.Value.IsSegment ? "an HLS segment" : "the source");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Backfill temp cleanup failed for {VideoId}", metadataId); }
            }
        }

        private async Task<LocalSource?> TryDownloadSourceAsync(IVideoStorageProvider provider, string? sourceKey, string tempDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(sourceKey)) return null;
            try
            {
                var ext = Path.GetExtension(sourceKey);
                var path = Path.Combine(tempDir, "source" + (ext.Length > 0 ? ext : ".mp4"));
                await using (var s = await provider.DownloadAsync(sourceKey, ct))
                await using (var fs = File.Create(path))
                    await s.CopyToAsync(fs, ct);
                return new LocalSource(path, false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Backfill: source {Key} unavailable, will try an HLS segment", sourceKey);
                return null;
            }
        }

        // masterPath = "videos/{jobId}/master.m3u8". Parse master -> first variant -> first segment (raw R2
        // playlists carry relative, tokenless URIs), download the segment for frame extraction.
        private async Task<LocalSource?> TryDownloadFirstSegmentAsync(IVideoStorageProvider provider, string masterPath, string tempDir, CancellationToken ct)
        {
            try
            {
                var masterDir = DirOf(masterPath);
                var variantRel = FirstResourceLine(await ReadTextAsync(provider, masterPath, ct));
                if (variantRel == null) return null;
                var variantPath = masterDir + "/" + variantRel;
                var variantDir = DirOf(variantPath);
                var segRel = FirstResourceLine(await ReadTextAsync(provider, variantPath, ct));
                if (segRel == null) return null;
                var segPath = variantDir + "/" + segRel;

                var path = Path.Combine(tempDir, "seg.ts");
                await using (var s = await provider.DownloadAsync(segPath, ct))
                await using (var fs = File.Create(path))
                    await s.CopyToAsync(fs, ct);
                return new LocalSource(path, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Backfill: HLS-segment fallback failed for {Master}", masterPath);
                return null;
            }
        }

        private static async Task<string> ReadTextAsync(IVideoStorageProvider provider, string key, CancellationToken ct)
        {
            await using var s = await provider.DownloadAsync(key, ct);
            using var reader = new StreamReader(s);
            return await reader.ReadToEndAsync(ct);
        }

        private static string DirOf(string key)
        {
            var i = key.LastIndexOf('/');
            return i > 0 ? key.Substring(0, i) : key;
        }

        // First non-empty, non-comment line = a relative resource URI (variant playlist or segment).
        private static string? FirstResourceLine(string playlist)
        {
            foreach (var raw in playlist.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                return line.Split('?')[0]; // raw R2 playlists have no query, but be defensive
            }
            return null;
        }

        private static int ParseLengthToSeconds(string? length)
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

        private readonly record struct LocalSource(string Path, bool IsSegment);
    }
}
