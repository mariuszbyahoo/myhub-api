using MyHub.VideoHosting.Infrastructure.Video;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Locks the behaviour that regressed live: a mux failure whose real cause is printed BEFORE the
    /// per-rendition libx264 statistics must be named in the extracted message, not buried behind the
    /// "...kb/s:.. / Conversion failed!" tail. Fixtures reproduce the actual exit-234 shape observed in
    /// production (all renditions encoded, then the mux step failed).
    /// </summary>
    public class FfmpegStderrTests
    {
        // The real per-rendition statistics dump captured from the production exit-234 failure, ending in
        // the kb/s tails and the generic "Conversion failed!" — the noise that hid the cause.
        private const string StatsNoise = @"
[libx264 @ 0x766cb8456c00] frame I:1     Avg QP:24.52  size: 66854
[libx264 @ 0x766cb8456c00] mb I  I16..4:  0.7%  4.2% 95.1%
[libx264 @ 0x766cb8456c00] 8x8 transform intra:4.2%
[libx264 @ 0x766cb8456c00] coded y,uvDC,uvAC intra: 97.2% 89.7% 60.5%
[libx264 @ 0x766cb8456c00] i8c dc,h,v,p: 57% 22% 12%  9%
[libx264 @ 0x766cb8456c00] kb/s:6743.28
[libx264 @ 0x766cb8449480] kb/s:33304.32
[libx264 @ 0x766cb844a040] kb/s:57098.64
[aac @ 0x766cb8460000] Qavg: 128.457
Conversion failed!
";

        [Fact]
        public void Names_the_mux_failure_and_drops_the_stats_tail()
        {
            // A muxing failure: the real cause is emitted first, then the encoders dump their stats.
            var stderr =
                "frame=  420 fps=210 q=-1.0 Lsize=   61498kB time=00:00:14.00 bitrate=35998.8kbits/s\n" +
                "[hls @ 0x55d0] Could not write header for output file #0 (incorrect codec parameters ?): Invalid argument\n" +
                StatsNoise;

            var result = FfmpegStderr.Extract(stderr);

            Assert.Contains("Could not write header", result);
            Assert.DoesNotContain("kb/s", result);          // stats dump gone
            Assert.False(result.TrimEnd().EndsWith("57098.64"));
            Assert.DoesNotContain("Conversion failed", result); // specific cause preferred over generic
        }

        [Fact]
        public void Names_the_silent_source_map_failure()
        {
            // The classic silent-source exit-234: "Unable to map stream" -> header write fails.
            var stderr =
                "[hls @ 0x55d0] Unable to map stream at a:0\n" +
                "[hls @ 0x55d0] Could not write header for output file #0: Invalid argument\n" +
                StatsNoise;

            var result = FfmpegStderr.Extract(stderr);

            Assert.Contains("map stream", result);
            Assert.DoesNotContain("kb/s", result);
        }

        [Fact]
        public void Falls_back_to_generic_marker_when_no_specific_cause_but_never_stats()
        {
            // Worst case: ffmpeg gave us only the stats dump + the generic marker. We must still return the
            // marker (best available) and NEVER leak the statistics as the "error".
            var result = FfmpegStderr.Extract(StatsNoise);

            Assert.Contains("Conversion failed", result);
            Assert.DoesNotContain("kb/s", result);
            Assert.DoesNotContain("Qavg", result);
        }

        [Fact]
        public void Empty_stderr_is_reported_cleanly()
        {
            Assert.Equal("(no stderr captured)", FfmpegStderr.Extract(""));
            Assert.Equal("(no stderr captured)", FfmpegStderr.Extract("   "));
        }
    }
}
