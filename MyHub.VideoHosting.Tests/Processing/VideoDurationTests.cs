using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure;
using MyHub.VideoHosting.Infrastructure.Video;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Processing
{
    /// <summary>
    /// KAN-157: numeric VideoMetadata.DurationSeconds — parsing (ffprobe + HLS playlist), the transcoder
    /// surfacing it, the manual idempotent backfill, and the additive DTO field.
    /// </summary>
    public class VideoDurationTests
    {
        // ================= parsing =================

        [Theory]
        [InlineData("12.345000\n", 12)]
        [InlineData("12.5\r\n", 13)]
        [InlineData("0.2", 1)]       // a sub-second clip is 1 s, never 0
        [InlineData("3600.000", 3600)]
        [InlineData("N/A", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        [InlineData("0", null)]
        [InlineData("-4", null)]
        public void Ffprobe_format_duration_is_parsed_to_whole_seconds(string? stdout, int? expected) =>
            Assert.Equal(expected, VideoDurationProbe.FromFfprobe(stdout));

        [Fact]
        public void Probe_args_read_only_the_container_duration()
        {
            var args = VideoDurationProbe.ProbeArgs("/tmp/x/source.mp4");
            Assert.Contains("-show_entries format=duration", args);
            Assert.EndsWith("\"/tmp/x/source.mp4\"", args);
        }

        private const string VodPlaylist =
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
            "#EXTINF:6.000000,\nseg_000.ts\n#EXTINF:6.000000,\nseg_001.ts\n#EXTINF:2.400000,\nseg_002.ts\n#EXT-X-ENDLIST\n";

        [Fact]
        public void A_vod_media_playlist_sums_its_segment_durations()
        {
            Assert.Equal(14, VideoDurationProbe.SumHlsMediaPlaylist(VodPlaylist));
            Assert.Equal(14, VideoDurationProbe.SumHlsMediaPlaylist(VodPlaylist.Replace("\n", "\r\n")));
            Assert.Equal(7, VideoDurationProbe.SumHlsMediaPlaylist("#EXTM3U\n#EXTINF:6.6\na.ts\n#EXT-X-ENDLIST")); // no title comma
        }

        [Theory]
        [InlineData("#EXTM3U\n#EXTINF:6.0,\nseg_000.ts\n")]                                    // unfinished: no ENDLIST
        [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000\nv0/index.m3u8\n#EXT-X-ENDLIST")] // master, no segments
        [InlineData("#EXTM3U\n#EXTINF:abc,\nseg_000.ts\n#EXT-X-ENDLIST")]                     // garbage duration
        [InlineData("")]
        [InlineData(null)]
        public void Anything_but_a_finished_media_playlist_is_unknown(string? text) =>
            Assert.Null(VideoDurationProbe.SumHlsMediaPlaylist(text));

        // ================= transcoder =================

        [Theory]
        [InlineData("100.040000\n", 100)]
        [InlineData("", null)] // an empty probe never fails the transcode — the duration is just unknown
        public async Task The_transcoder_returns_the_probed_source_duration(string durationStdout, int? expected)
        {
            var outDir = Path.Combine(Path.GetTempPath(), "kan157-" + Guid.NewGuid().ToString("N"));
            try
            {
                var result = await new HlsLadderTranscoder(new DurationProc(durationStdout))
                    .TranscodeAsync("/src.mp4", outDir, CancellationToken.None);
                Assert.Equal(expected, result.DurationSeconds);
            }
            finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); }
        }

        [Fact]
        public async Task Without_a_caller_duration_the_probed_one_drives_progress()
        {
            var outDir = Path.Combine(Path.GetTempPath(), "kan157-" + Guid.NewGuid().ToString("N"));
            var seen = new List<int>();
            try
            {
                await new HlsLadderTranscoder(new DurationProc("100.0\n", stderrLine: "frame=1 time=00:00:50.00 bitrate=1"))
                    .TranscodeAsync("/src.mp4", outDir, CancellationToken.None, onProgress: p => { seen.Add(p); return Task.CompletedTask; });
                Assert.Equal(new[] { 49 }, seen); // 50 s of 100 s, scaled to 0..99
            }
            finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); }
        }

        private sealed class DurationProc : IProcessRunner
        {
            private readonly string _duration;
            private readonly string? _stderrLine;
            public DurationProc(string duration, string? stderrLine = null) { _duration = duration; _stderrLine = stderrLine; }

            public async Task<(int ExitCode, string Stderr)> RunAsync(string fileName, string arguments, CancellationToken ct, Func<string, Task>? onStderrLine = null, string? timeoutKey = null)
            {
                if (_stderrLine != null && onStderrLine != null) await onStderrLine(_stderrLine);
                return (0, "");
            }

            public Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(string fileName, string arguments, CancellationToken ct)
                => Task.FromResult((0,
                    arguments.Contains("format=duration") ? _duration
                    : arguments.Contains("stream=height") ? "1080"
                    : arguments.Contains("stream=codec_name") ? "codec_name=h264\npix_fmt=yuv420p\n"
                    : "1", ""));
        }

        // ================= backfill =================

        private sealed class Library
        {
            public readonly AppDbContext Db;
            public readonly FakeStorage Storage = new();
            public readonly FakeProbe Probe = new();
            private readonly string _temp = Path.Combine(Path.GetTempPath(), "kan157-bf-" + Guid.NewGuid().ToString("N"));

            public Library() => Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase("kan157-" + Guid.NewGuid()).Options);

            public VideoDurationBackfillJob Job() => new(Db, new FakeResolver(Storage), Probe,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ProcessingTempDir"] = _temp }).Build(),
                NullLogger<VideoDurationBackfillJob>.Instance);

            public Guid AddVideo(int? duration = null, bool withPlaylist = true, string? sourceBytes = null, bool hls = true)
            {
                var id = Guid.NewGuid();
                var jobId = Guid.NewGuid();
                var qualities = new Dictionary<string, string>
                {
                    ["720p"] = $"videos/{jobId}/v1/index.m3u8",
                    ["360p"] = $"videos/{jobId}/v0/index.m3u8",
                };
                Db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = id, JobId = jobId, Name = "n", Description = "d", Length = "free text", ThumbnailName = "",
                    BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow, DurationSeconds = duration,
                    HlsMasterPlaylistPath = hls ? $"videos/{jobId}/master.m3u8" : null,
                    AvailableQualities = JsonSerializer.Serialize(qualities),
                });
                var sourcePath = $"sources/{jobId}/source.mp4";
                Db.ProcessingJobs.Add(new ProcessingJob { Id = jobId, SourceStoragePath = sourcePath, SourceFileName = "s.mp4", Title = "n", Description = "d", Length = "" });
                if (withPlaylist) Storage.Objects[$"videos/{jobId}/v0/index.m3u8"] = VodPlaylist;
                if (sourceBytes != null) Storage.Objects[sourcePath] = sourceBytes;
                Db.SaveChanges();
                return id;
            }

            public int? Duration(Guid id) => Db.VideosMetadata.AsNoTracking().Single(v => v.Id == id).DurationSeconds;
        }

        [Fact]
        public async Task Backfill_sets_the_duration_from_the_lowest_rung_playlist_then_from_the_source()
        {
            var lib = new Library();
            lib.Probe.FileDuration = 42;
            var fromPlaylist = lib.AddVideo();
            var fromSource = lib.AddVideo(withPlaylist: false, sourceBytes: "fake-mp4");
            var alreadySet = lib.AddVideo(duration: 999);
            var notTranscoded = lib.AddVideo(hls: false);

            var result = await lib.Job().ExecuteAsync(CancellationToken.None);

            Assert.Equal(14, lib.Duration(fromPlaylist));
            Assert.Equal(42, lib.Duration(fromSource));
            Assert.Equal(999, lib.Duration(alreadySet));   // never overwritten
            Assert.Null(lib.Duration(notTranscoded));      // no HLS ladder -> not a candidate
            Assert.Equal(new VideoDurationBackfillJob.Result(Candidates: 2, FromPlaylist: 1, FromSource: 1, Unresolved: 0), result);
            Assert.Single(lib.Probe.ProbedFiles);          // ffprobe only for the row with no playlist
            Assert.DoesNotContain(lib.Storage.Downloaded, p => p.Contains("/v1/")); // the LOWEST rung was read
        }

        [Fact]
        public async Task A_second_backfill_run_is_a_no_op()
        {
            var lib = new Library();
            lib.Probe.FileDuration = 42;
            var a = lib.AddVideo();
            var b = lib.AddVideo(withPlaylist: false, sourceBytes: "fake-mp4");
            await lib.Job().ExecuteAsync(CancellationToken.None);
            lib.Storage.Downloaded.Clear();
            lib.Probe.ProbedFiles.Clear();

            var second = await lib.Job().ExecuteAsync(CancellationToken.None);

            Assert.Equal(new VideoDurationBackfillJob.Result(0, 0, 0, 0), second);
            Assert.Empty(lib.Storage.Downloaded);
            Assert.Empty(lib.Probe.ProbedFiles);
            Assert.Equal(14, lib.Duration(a));
            Assert.Equal(42, lib.Duration(b));
        }

        [Fact]
        public async Task An_unresolvable_video_stays_null_and_does_not_stop_the_rest()
        {
            var lib = new Library();
            var noSource = lib.AddVideo(withPlaylist: false);                     // no playlist, source gone
            var broken = lib.AddVideo(withPlaylist: false, sourceBytes: "x");
            lib.Probe.ThrowFor = "x";                                              // probe blows up on this one
            var good = lib.AddVideo();

            var result = await lib.Job().ExecuteAsync(CancellationToken.None);

            Assert.Null(lib.Duration(noSource));
            Assert.Null(lib.Duration(broken));
            Assert.Equal(14, lib.Duration(good));
            Assert.Equal(2, result.Unresolved);
        }

        [Fact]
        public void The_backfill_is_not_registered_to_run_on_startup()
        {
            // Manual trigger only: it must not be a hosted service (those start with the app).
            Assert.False(typeof(Microsoft.Extensions.Hosting.IHostedService).IsAssignableFrom(typeof(VideoDurationBackfillJob)));
        }

        // ================= DTOs =================

        [Fact]
        public async Task Dtos_carry_duration_seconds_and_keep_length()
        {
            var lib = new Library();
            var id = lib.AddVideo(duration: 125);
            var repo = new FilmsRepository(lib.Db);

            var detail = await repo.GetVideoMetadata(id);
            var tile = Assert.Single((await repo.GetFilmsPaginatedResult("", 1, 10)).Films, f => f.Id == id);

            Assert.Equal(125, detail.DurationSeconds);
            Assert.Equal("free text", detail.Length);
            Assert.Equal(125, tile.DurationSeconds);
            Assert.Equal("free text", tile.Length);
            Assert.Contains("\"length\":\"free text\"", JsonSerializer.Serialize(tile, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Contains("\"durationSeconds\":125", JsonSerializer.Serialize(tile, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        // ================= fakes =================

        private sealed class FakeProbe : IVideoDurationProbe
        {
            public int? FileDuration;
            public string? ThrowFor;
            public readonly List<string> ProbedFiles = new();
            public Task<int?> ProbeFileAsync(string path, CancellationToken ct)
            {
                ProbedFiles.Add(path);
                if (ThrowFor != null && File.ReadAllText(path) == ThrowFor) throw new InvalidOperationException("ffprobe exploded");
                return Task.FromResult(FileDuration);
            }
            public int? FromHlsMediaPlaylist(string playlistText) => VideoDurationProbe.SumHlsMediaPlaylist(playlistText);
        }

        private sealed class FakeResolver : IVideoStorageProviderResolver
        {
            private readonly IVideoStorageProvider _p;
            public FakeResolver(IVideoStorageProvider p) => _p = p;
            public IVideoStorageProvider Resolve(VideoFormat format) => _p;
        }

        private sealed class FakeStorage : IVideoStorageProvider
        {
            public readonly Dictionary<string, string> Objects = new();
            public readonly List<string> Downloaded = new();
            public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default)
            {
                Downloaded.Add(storagePath);
                if (!Objects.TryGetValue(storagePath, out var body)) throw new FileNotFoundException(storagePath);
                return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(body)));
            }
            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default) => Task.FromResult(Objects.ContainsKey(storagePath));
            public Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null) => Task.CompletedTask;
            public Task DeleteAsync(string storagePath, CancellationToken ct = default) => Task.CompletedTask;
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default) => Task.CompletedTask;
            public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry) => throw new NotImplementedException();
            public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry) => throw new NotImplementedException();
            public VideoFormat Format => VideoFormat.TwoD;
        }
    }

    /// <summary>
    /// KAN-157 acceptance: a real short fixture through the real transcoder + ProcessRunner yields a numeric
    /// duration. Category "RequiresFfmpeg" — reported SKIPPED (with the reason) where ffmpeg is not on PATH.
    /// </summary>
    [Trait("Category", "RequiresFfmpeg")]
    public class VideoDurationFfmpegTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "kan157-ffmpeg-" + Guid.NewGuid().ToString("N"));
        public VideoDurationFfmpegTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [FfmpegFact]
        public async Task A_three_second_fixture_transcodes_with_duration_three()
        {
            var src = Path.Combine(_dir, "fixture.mp4");
            var (exit, _, stderr) = await new ProcessRunner().RunCapturingStdoutAsync("ffmpeg",
                $"-hide_banner -loglevel error -y -f lavfi -i testsrc=size=320x240:rate=25 -t 3 -c:v libx264 -pix_fmt yuv420p \"{src}\"",
                CancellationToken.None);
            Assert.True(exit == 0, $"fixture generation failed: {stderr}");

            var result = await new HlsLadderTranscoder(new ProcessRunner())
                .TranscodeAsync(src, Path.Combine(_dir, "out"), CancellationToken.None);

            Assert.Equal(3, result.DurationSeconds);
            // The backfill's HLS path agrees with ffprobe on the same video.
            var playlist = await File.ReadAllTextAsync(Path.Combine(_dir, "out", "v0", "index.m3u8"));
            Assert.Equal(3, VideoDurationProbe.SumHlsMediaPlaylist(playlist));
        }
    }
}
