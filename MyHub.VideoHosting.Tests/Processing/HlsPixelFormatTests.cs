using System.Diagnostics;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Infrastructure;
using MyHub.VideoHosting.Infrastructure.Video;

namespace MyHub.VideoHosting.Tests.Processing
{
    /// <summary>
    /// KAN-143: a 10-bit / 4:2:2 source (APV/HEVC/ProRes from a pro camera, 10-bit HDR phone footage) made
    /// every rung fail with libx264 "Could not open encoder" (-22), and each retry failed identically. The
    /// ladder now forces yuv420p on every rung, and deterministic encoder failures are non-retryable.
    /// </summary>
    public class HlsPixelFormatTests
    {
        // Real ffmpeg 8 stderr for the pre-fix command on a yuv422p10le source (input dump + failure block).
        private const string EncoderOpenFailureStderr = """
              Stream #0:0[0x1](und): Video: hevc (Rext) (hev1 / 0x31766568), yuv422p10le(tv, progressive), 320x240 [SAR 1:1 DAR 4:3], 29 kb/s, 25 fps, 25 tbr, 12800 tbn (default)
            x264 [error]: high profile doesn't support 4:2:2
            [libx264 @ 00000268ec697cc0] Error setting profile high.
            [libx264 @ 00000268ec697cc0] Possible profiles: baseline main high high10 high422 high444
            [vost#0:0/libx264 @ 00000268ec697740] [enc:libx264 @ 00000268ec648540] Error while opening encoder - maybe incorrect parameters such as bit_rate, rate, width or height.
            [fc#0 @ 00000268ec685280] Error sending frames to consumers: Invalid argument
            [vost#0:0/libx264 @ 00000268ec697740] [enc:libx264 @ 00000268ec648540] Could not open encoder before EOF
            [vost#0:0/libx264 @ 00000268ec697740] Task finished with error code: -22 (Invalid argument)
            Conversion failed!
            """;

        private const string IoFailureStderr = """
            [hls @ 0000020a1c2b4c00] Opening '/tmp/myhub-processing/x/output/v0/seg_004.ts' for writing
            [hls @ 0000020a1c2b4c00] Failed to open file '/tmp/myhub-processing/x/output/v0/seg_004.ts'
            av_interleaved_write_frame(): Input/output error
            [out#0/hls @ 0000020a1c2b4c00] Error muxing a packet
            Conversion failed!
            """;

        // ================= argument builder =================

        [Theory]
        [InlineData(VideoFormat.TwoD, 2160)]
        [InlineData(VideoFormat.TwoD, 240)]
        [InlineData(VideoFormat.VR, 2160)]
        public void Every_video_rung_is_converted_to_yuv420p(VideoFormat format, int sourceHeight)
        {
            var rungs = HlsLadderTranscoder.SelectRungs(format, sourceHeight);
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/s.mp4", "/o", rungs, hasAudio: true, threads: 3);

            for (int i = 0; i < rungs.Count; i++)
                Assert.Contains($"[s{i}]scale=-2:{rungs[i].Height},format=yuv420p[v{i}o]", args);
            Assert.Equal(rungs.Count, Regex.Matches(args, "format=yuv420p").Count);
            Assert.Equal(rungs.Count, Regex.Matches(args, @"-map ""\[v\d+o\]""").Count); // every mapped video output is a converted one
        }

        [Fact]
        public void The_rest_of_the_command_is_unchanged()
        {
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.TwoD, 1080);
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/s.mp4", "/o", rungs, hasAudio: true, threads: 3);

            // The KAN-112 thread cap and the encoder settings stay exactly as they were.
            Assert.StartsWith("-y -filter_complex_threads 3 -threads 3 -i \"/s.mp4\" ", args);
            Assert.Contains("-c:v libx264 -threads 3 -preset veryfast -profile:v high -sc_threshold 0 -g 48 -keyint_min 48 ", args);
            Assert.Contains("-f hls -hls_time 6 -hls_playlist_type vod -hls_flags independent_segments -hls_segment_type mpegts ", args);
            Assert.DoesNotContain("-pix_fmt", args); // one mechanism only: the per-chain format filter
        }

        // ================= retry classification =================

        [Theory]
        [InlineData(EncoderOpenFailureStderr)]
        [InlineData("[vost#0:0 @ 00000228f3e21200] Unknown encoder 'nosuch'\nError opening output files: Encoder not found")]
        [InlineData("[in#0 @ 0000015726735140] Error opening input: Invalid data found when processing input")]
        [InlineData("Error initializing output stream 0:0 -- Error while opening encoder for output stream #0:0 - maybe incorrect parameters such as bit_rate, rate, width or height")]
        [InlineData("[enc:libx264 @ 0x1] Task finished with error code: -22 (Invalid argument)")]
        public void Deterministic_encoder_failures_are_non_retryable(string stderr) =>
            Assert.True(FfmpegFailureClassifier.IsNonRetryable(stderr));

        [Theory]
        [InlineData(IoFailureStderr)]
        [InlineData("[out#0/hls @ 0x1] Error writing trailer: No space left on device")]
        [InlineData("[hls @ 0x1] Could not write header (incorrect codec parameters ?): Invalid argument")] // EINVAL outside encoder-open
        [InlineData("")]
        [InlineData(null)]
        public void Transient_or_unrecognised_failures_stay_retryable(string? stderr) =>
            Assert.False(FfmpegFailureClassifier.IsNonRetryable(stderr));

        [Fact]
        public async Task An_encoder_open_failure_throws_non_retryable_naming_the_source_pix_fmt_and_codec()
        {
            var proc = new ScriptedProc(exit: 234, stderr: EncoderOpenFailureStderr,
                probe: "codec_name=apv\nwidth=3840\nheight=2160\npix_fmt=yuv422p10le\nbits_per_raw_sample=N/A\n");

            var ex = await Assert.ThrowsAsync<NonRetryableTranscodeException>(() => RunAsync(proc));

            Assert.Contains("codec=apv", ex.Message);
            Assert.Contains("pix_fmt=yuv422p10le", ex.Message);
            Assert.Contains("bit_depth=10", ex.Message);
            Assert.Contains("Could not open encoder", ex.Message);
        }

        [Fact]
        public async Task Without_probe_data_the_source_facts_are_parsed_from_ffmpeg_stderr()
        {
            var proc = new ScriptedProc(exit: 234, stderr: EncoderOpenFailureStderr, probe: "");

            var ex = await Assert.ThrowsAsync<NonRetryableTranscodeException>(() => RunAsync(proc));

            Assert.Contains("codec=hevc, pix_fmt=yuv422p10le, size=320x240, bit_depth=10", ex.Message);
        }

        [Fact]
        public async Task An_io_failure_stays_an_ordinary_retryable_exception()
        {
            var proc = new ScriptedProc(exit: 1, stderr: IoFailureStderr, probe: "");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(proc));
            Assert.IsNotType<NonRetryableTranscodeException>(ex);
        }

        // ================= source facts =================

        [Fact]
        public void Ffprobe_output_is_parsed_with_bit_depth_derived_from_pix_fmt_when_NA()
        {
            var info = SourceVideoInfo.FromFfprobe("codec_name=hevc\r\nwidth=320\r\nheight=240\r\npix_fmt=yuv422p10le\r\nbits_per_raw_sample=N/A\r\n");
            Assert.Equal(new SourceVideoInfo("hevc", "yuv422p10le", 320, 240, 10), info);
        }

        [Theory]
        [InlineData("yuv420p", 8)]
        [InlineData("yuvj420p", 8)]
        [InlineData("yuva420p", 8)]
        [InlineData("yuv420p10le", 10)]
        [InlineData("yuv444p12le", 12)]
        [InlineData("p010le", 10)]
        [InlineData("gray10le", 10)]
        [InlineData("rgb48le", null)]
        [InlineData(null, null)]
        public void Bit_depth_from_pix_fmt(string? pixFmt, int? expected) =>
            Assert.Equal(expected, SourceVideoInfo.BitDepthFromPixFmt(pixFmt));

        [Fact]
        public void An_empty_probe_is_unknown_and_never_throws()
        {
            Assert.True(SourceVideoInfo.FromFfprobe("").IsEmpty);
            Assert.True(SourceVideoInfo.FromFfprobe("1").IsEmpty);
            Assert.True(SourceVideoInfo.FromFfmpegStderr("garbage").IsEmpty);
        }

        private static async Task RunAsync(IProcessRunner proc)
        {
            var outDir = Path.Combine(Path.GetTempPath(), "kan143-" + Guid.NewGuid().ToString("N"));
            try { await new HlsLadderTranscoder(proc).TranscodeAsync("/src.mp4", outDir, CancellationToken.None); }
            finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); }
        }

        private sealed class ScriptedProc : IProcessRunner
        {
            private readonly int _exit;
            private readonly string _stderr, _probe;
            public ScriptedProc(int exit, string stderr, string probe) { _exit = exit; _stderr = stderr; _probe = probe; }

            public Task<(int ExitCode, string Stderr)> RunAsync(string fileName, string arguments, CancellationToken ct, Func<string, Task>? onStderrLine = null, string? timeoutKey = null)
                => Task.FromResult((_exit, _stderr));

            public Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(string fileName, string arguments, CancellationToken ct)
                => Task.FromResult((0,
                    arguments.Contains("stream=codec_name") ? _probe
                    : arguments.Contains("stream=height") ? "1080"
                    : "1", ""));
        }
    }

    /// <summary>
    /// Real-ffmpeg end-to-end check (KAN-143): generates a tiny fixture at test time, runs the real
    /// transcoder through the real ProcessRunner, and ffprobes an output segment. Category "RequiresFfmpeg";
    /// where ffmpeg/ffprobe are not on PATH (e.g. the GitHub-hosted PR runner) each test is reported as
    /// SKIPPED with that reason — visible in the test output, never silently passed.
    /// </summary>
    [Trait("Category", "RequiresFfmpeg")]
    public class HlsPixelFormatFfmpegTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "kan143-ffmpeg-" + Guid.NewGuid().ToString("N"));
        public HlsPixelFormatFfmpegTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [FfmpegFact]
        public async Task A_422_10bit_source_transcodes_to_yuv420p()
        {
            var src = await MakeFixtureAsync(tenBit422: true);
            Assert.Equal("yuv422p10le", await ProbeAsync(src));

            var result = await new HlsLadderTranscoder(new ProcessRunner())
                .TranscodeAsync(src, Path.Combine(_dir, "out"), CancellationToken.None);

            Assert.Equal(new[] { 360 }, result.Heights); // 240p fixture -> the single lowest rung
            Assert.Equal("yuv420p", await ProbeAsync(Path.Combine(_dir, "out", "v0", "seg_000.ts")));
        }

        [FfmpegFact]
        public async Task An_8bit_420_source_still_transcodes_to_yuv420p()
        {
            var src = await MakeFixtureAsync(tenBit422: false);

            var result = await new HlsLadderTranscoder(new ProcessRunner())
                .TranscodeAsync(src, Path.Combine(_dir, "out"), CancellationToken.None);

            Assert.Equal(new[] { 360 }, result.Heights);
            Assert.True(File.Exists(Path.Combine(_dir, "out", "master.m3u8")));
            Assert.Equal("yuv420p", await ProbeAsync(Path.Combine(_dir, "out", "v0", "seg_000.ts")));
        }

        // 4:2:2 10-bit: libx265 if the build has it, else ffv1 in .mkv (both lossless-enough and tiny).
        private async Task<string> MakeFixtureAsync(bool tenBit422)
        {
            string path, codec;
            if (!tenBit422) { path = Path.Combine(_dir, "fixture8.mp4"); codec = "-c:v libx264 -pix_fmt yuv420p"; }
            else if (FfmpegFactAttribute.HasEncoder("libx265")) { path = Path.Combine(_dir, "fixture.mp4"); codec = "-c:v libx265 -pix_fmt yuv422p10le"; }
            else { path = Path.Combine(_dir, "fixture.mkv"); codec = "-c:v ffv1 -pix_fmt yuv422p10le"; }

            var (exit, _, stderr) = await new ProcessRunner().RunCapturingStdoutAsync("ffmpeg",
                $"-hide_banner -loglevel error -y -f lavfi -i testsrc=size=320x240:rate=25 -t 2 {codec} \"{path}\"", CancellationToken.None);
            Assert.True(exit == 0, $"fixture generation failed: {stderr}");
            return path;
        }

        private static async Task<string> ProbeAsync(string path)
        {
            var (_, stdout, _) = await new ProcessRunner().RunCapturingStdoutAsync("ffprobe",
                $"-v error -select_streams v:0 -show_entries stream=pix_fmt -of csv=p=0 \"{path}\"", CancellationToken.None);
            // MPEG-TS lists the stream once under its program and once at top level -> take the first line.
            return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        }
    }

    /// <summary>A [Fact] that reports itself SKIPPED (with the reason) when ffmpeg/ffprobe are not on PATH.</summary>
    public sealed class FfmpegFactAttribute : FactAttribute
    {
        private static readonly Lazy<string?> Encoders = new(() => Run("ffmpeg", "-hide_banner -encoders") is { } enc && Run("ffprobe", "-version") != null ? enc : null);

        public FfmpegFactAttribute()
        {
            if (Encoders.Value == null)
                Skip = "RequiresFfmpeg: ffmpeg/ffprobe not found on PATH — run on a machine with ffmpeg to execute this test.";
        }

        internal static bool HasEncoder(string name) => Encoders.Value is { } e && Regex.IsMatch(e, $@"\s{Regex.Escape(name)}\s");

        private static string? Run(string file, string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
                if (p == null) return null;
                var stdout = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(true); } catch { } return null; }
                return p.ExitCode == 0 ? stdout.Result : null;
            }
            catch { return null; }
        }
    }
}
