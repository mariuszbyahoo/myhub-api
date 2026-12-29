using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// Builds an adaptive HLS ladder with ffmpeg (libx264). Ladder rungs above the source height are
    /// skipped so the pipeline never upscales. The 2D ladder tops at 2160; the VR ladder is 360-tuned —
    /// taller rungs up to 8K at much higher bitrates (equirectangular pixels are spread over a sphere, so
    /// a given height needs several× the flat-video bitrate). The full frame is preserved (scale by height
    /// only, width auto-even -> aspect kept, no crop/reprojection). Used by the transcode job and directly
    /// testable in isolation.
    /// </summary>
    public class HlsLadderTranscoder : IHlsLadderTranscoder
    {
        private readonly IProcessRunner _proc;
        private readonly TranscodeThreadOptions _threads;
        private readonly ILogger<HlsLadderTranscoder> _logger;

        // height -> (avg, max, buffer) kbps
        private static readonly (int Height, int VBitrate, int MaxRate, int BufSize)[] Ladder =
        {
            (360,  600,   800,   1200),   // weak-network floor: ~0.6 Mbps avg video (+128k aac ≈ 0.73 Mbps total)
            (480,  1400,  1600,  2100),
            (720,  2800,  3200,  4200),
            (1080, 5000,  5500,  7500),
            (1440, 8000,  8800,  12000),
            (2160, 14000, 15400, 21000),
        };

        // VR (equirectangular 360/180) ladder — 360-tuned: same heights as 2D but MUCH higher bitrates
        // (equirect pixels are spread over a sphere, so a given height needs several× the flat-video
        // bitrate). Full frame preserved (the shared scale=-2:{height} keeps the source aspect; no v360 ->
        // no reprojection) and rungs above source are skipped (no upscale above source).
        //
        // MVP CAP AT 2160: a real-encode smoke (2026-07-11) showed the higher rungs (2880/3840/4320 at
        // 45–90 Mbps) are an OOM / multi-hour risk on the 4-core/15 GB VPS. They are deferred until the box
        // is upgraded (or encoding moves to hardware/cloud); reinstate them here when that happens.
        private static readonly (int Height, int VBitrate, int MaxRate, int BufSize)[] VrLadder =
        {
            (360,   900,    1050,   1500),   // VR weak-network floor: a touch higher than 2D, still a real floor
            (480,   2000,   2300,   3000),
            (720,   4000,   4600,   6000),
            (1080,  8000,   9000,   12000),
            (1440,  14000,  15600,  21000),
            (2160,  28000,  31000,  42000),
        };

        public HlsLadderTranscoder(IProcessRunner proc, TranscodeThreadOptions? threads = null, ILogger<HlsLadderTranscoder>? logger = null)
        {
            _proc = proc;
            _threads = threads ?? new TranscodeThreadOptions();
            _logger = logger ?? NullLogger<HlsLadderTranscoder>.Instance;
        }

        // Ladder selection, source-capped, exposed for unit tests (the VR rung config is what matters —
        // a full 8K encode is not run in CI). Never upscales: only rungs at or below the source height are
        // kept; a source shorter than the lowest rung yields that single lowest rung.
        internal static List<(int Height, int VBitrate, int MaxRate, int BufSize)> SelectRungs(VideoFormat format, int sourceHeight)
        {
            var ladder = format == VideoFormat.VR ? VrLadder : Ladder;
            var rungs = ladder.Where(r => r.Height <= sourceHeight).ToList();
            if (rungs.Count == 0) rungs.Add(ladder[0]);
            return rungs;
        }

        public async Task<HlsLadderResult> TranscodeAsync(string sourcePath, string outputDir, CancellationToken ct,
            Func<int, Task>? onProgress = null, int? durationSeconds = null, VideoFormat format = VideoFormat.TwoD)
        {
            Directory.CreateDirectory(outputDir);

            // Logged up front so the next unusual input (10-bit, 4:2:2, alpha, an exotic codec) is
            // diagnosable from the logs alone, whatever happens to the encode afterwards.
            var source = await ProbeSourceInfoAsync(sourcePath, ct);
            _logger.LogInformation("Transcode source {Source}: codec_name={CodecName}, pix_fmt={PixFmt}, {Width}x{Height}, bit_depth={BitDepth}",
                sourcePath, source.CodecName ?? "?", source.PixFmt ?? "?", source.Width?.ToString() ?? "?", source.Height?.ToString() ?? "?",
                source.BitDepth?.ToString() ?? "?");

            var sourceHeight = await ProbeHeightAsync(sourcePath, ct) ?? 1080;
            // A silent source has no audio stream. The maps below are optional (0:a:0?) but the HLS
            // var_stream_map is NOT — it must reference audio only when audio actually exists, otherwise
            // ffmpeg fails with "Unable to map stream at a:0" -> "Could not write header" -> exit 234.
            var hasAudio = await ProbeHasAudioAsync(sourcePath, ct);
            var rungs = SelectRungs(format, sourceHeight);

            // KAN-157: the numeric duration persisted on VideoMetadata.DurationSeconds. Container-level only
            // (no decode); a probe that returns nothing leaves it null and never fails the transcode. It also
            // drives progress when the caller had no usable duration (the admin-typed Length is free text).
            var probedDuration = await new VideoDurationProbe(_proc).ProbeFileAsync(sourcePath, ct);
            if (durationSeconds is not > 0) durationSeconds = probedDuration;

            var args = BuildHlsLadderArgs(sourcePath, outputDir, rungs, hasAudio, _threads.ResolvedFfmpegThreads);
            var (exit, stderr) = await _proc.RunAsync("ffmpeg", args, ct, async line =>
            {
                if (durationSeconds is > 0 && onProgress != null)
                {
                    var m = Regex.Match(line, @"time=(\d{2}):(\d{2}):(\d{2})");
                    if (m.Success)
                    {
                        var secs = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value);
                        var pct = Math.Clamp((int)(secs * 99.0 / durationSeconds.Value), 0, 99);
                        await onProgress(pct);
                    }
                }
            });
            if (exit != 0)
            {
                // A deterministic failure (the encoder cannot be opened for this input, an unparseable file)
                // fails identically on every retry, so it is surfaced as non-retryable with the source facts
                // in the message; everything else stays an ordinary, retryable failure.
                if (FfmpegFailureClassifier.IsNonRetryable(stderr))
                {
                    var facts = source.IsEmpty ? SourceVideoInfo.FromFfmpegStderr(stderr) : source;
                    throw new NonRetryableTranscodeException(
                        $"ffmpeg exited {exit}: cannot transcode this source ({facts}); not retried. {FfmpegStderr.Extract(stderr)}");
                }
                throw new InvalidOperationException($"ffmpeg exited {exit}: {FfmpegStderr.Extract(stderr)}");
            }

            var qualities = new Dictionary<string, string>();
            for (int i = 0; i < rungs.Count; i++)
                qualities[$"{rungs[i].Height}p"] = $"v{i}/index.m3u8";

            return new HlsLadderResult
            {
                MasterPlaylistRelativePath = "master.m3u8",
                Qualities = qualities,
                Heights = rungs.Select(r => r.Height).ToList(),
                DurationSeconds = probedDuration
            };
        }

        // internal for regression tests (see HlsLadderArgsTests): the audio-conditional var_stream_map
        // is the crux of the silent-source fix and must be guarded.
        //
        // threads caps every pool ffmpeg would otherwise size to the full core count (see
        // TranscodeThreadOptions): -filter_complex_threads for the split/scale graph, -threads before -i
        // for the decoder, -threads after -c:v for each libx264 encoder. Capping only the encoder would
        // leave the decoder and the scalers free to take every core.
        internal static string BuildHlsLadderArgs(string sourcePath, string outputDir, List<(int Height, int VBitrate, int MaxRate, int BufSize)> rungs, bool hasAudio, int threads)
        {
            var n = rungs.Count;
            var sb = new StringBuilder();
            sb.Append($"-y -filter_complex_threads {threads} -threads {threads} -i \"{sourcePath}\" ");

            // Split source video into N height-scaled outputs (width auto-even, no upscale). Every rung ends in
        // format=yuv420p: without it ffmpeg keeps the source pixel format, and a 10-bit / 4:2:2 / 4:4:4 /
        // alpha source makes libx264 (8-bit build, profile high) fail with "Could not open encoder" (KAN-143).
        // 8-bit 4:2:0 is also the most widely playable H.264 format across browsers and devices.
            var fc = new StringBuilder();
            fc.Append($"[0:v]split={n}");
            for (int i = 0; i < n; i++) fc.Append($"[s{i}]");
            fc.Append(';');
            for (int i = 0; i < n; i++)
                fc.Append($"[s{i}]scale=-2:{rungs[i].Height},format=yuv420p[v{i}o]{(i < n - 1 ? ";" : "")}");
            sb.Append($"-filter_complex \"{fc}\" ");

            // One video map per rung; add an audio map per rung ONLY when the source has audio, so the
            // mapped streams always match the var_stream_map below (silent source => video-only HLS).
            for (int i = 0; i < n; i++)
            {
                sb.Append($"-map \"[v{i}o]\" ");
                if (hasAudio) sb.Append("-map 0:a:0? ");
            }

            sb.Append($"-c:v libx264 -threads {threads} -preset veryfast -profile:v high -sc_threshold 0 -g 48 -keyint_min 48 ");
            for (int i = 0; i < n; i++)
                sb.Append($"-b:v:{i} {rungs[i].VBitrate}k -maxrate:v:{i} {rungs[i].MaxRate}k -bufsize:v:{i} {rungs[i].BufSize}k ");
            if (hasAudio) sb.Append("-c:a aac -b:a 128k -ac 2 ");

            // var_stream_map MUST agree with the actual mapped streams: pair audio only when present,
            // otherwise ffmpeg can't resolve a:{i} and exits 234 (EINVAL) at HLS header write.
            var varMap = string.Join(" ", Enumerable.Range(0, n).Select(i => hasAudio ? $"v:{i},a:{i}" : $"v:{i}"));
            sb.Append("-f hls -hls_time 6 -hls_playlist_type vod -hls_flags independent_segments -hls_segment_type mpegts ");
            sb.Append($"-hls_segment_filename \"{Path.Combine(outputDir, "v%v", "seg_%03d.ts")}\" ");
            sb.Append($"-master_pl_name master.m3u8 -var_stream_map \"{varMap}\" ");
            sb.Append($"\"{Path.Combine(outputDir, "v%v", "index.m3u8")}\"");
            return sb.ToString();
        }

        // All probes go through IProcessRunner rather than starting ffprobe directly, so they inherit the
        // hard timeout + process-tree kill: a crafted container can make ffprobe hang while scanning for a
        // stream, which would otherwise wedge a Hangfire worker before the encode even starts.
        private async Task<int?> ProbeHeightAsync(string sourcePath, CancellationToken ct)
        {
            var args = $"-v error -select_streams v:0 -show_entries stream=height -of csv=p=0 \"{sourcePath}\"";
            var (_, stdout, _) = await _proc.RunCapturingStdoutAsync("ffprobe", args, ct);
            return int.TryParse(stdout.Trim(), out var h) ? h : (int?)null;
        }

        // Diagnostic only: an empty/failed probe yields Unknown and never fails the transcode.
        private async Task<SourceVideoInfo> ProbeSourceInfoAsync(string sourcePath, CancellationToken ct)
        {
            var (_, stdout, _) = await _proc.RunCapturingStdoutAsync("ffprobe", SourceVideoInfo.ProbeArgs(sourcePath), ct);
            return SourceVideoInfo.FromFfprobe(stdout);
        }

        // True if the source has at least one audio stream. Drives audio-conditional args so a silent
        // video (no audio track) transcodes to a video-only HLS ladder instead of failing at header write.
        private async Task<bool> ProbeHasAudioAsync(string sourcePath, CancellationToken ct)
        {
            var args = $"-v error -select_streams a -show_entries stream=index -of csv=p=0 \"{sourcePath}\"";
            var (_, stdout, _) = await _proc.RunCapturingStdoutAsync("ffprobe", args, ct);
            return !string.IsNullOrWhiteSpace(stdout);
        }

    }
}
