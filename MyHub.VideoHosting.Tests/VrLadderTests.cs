using System.Linq;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Infrastructure.Video;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The VR forward-port keeps ABR: VideoFormat.VR runs a MULTI-RENDITION HLS ladder, 360-tuned — same
    // heights as 2D but much higher bitrates, source-capped (no upscale), full-frame equirectangular
    // preserved. MVP CAP: the ladder tops at 2160 (the 2880/3840/4320 rungs are deferred — a real-encode
    // smoke showed they're an OOM/multi-hour risk on the 4-core/15 GB VPS). These lock the ladder CONFIG.
    public class VrLadderTests
    {
        [Fact]
        public void Vr_ladder_is_source_capped_and_multi_rendition_for_a_small_clip()
        {
            // A "small" VR clip (720p) still yields multiple renditions, and never a rung above the source.
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.VR, 720);
            Assert.True(rungs.Count >= 2, "a 720p VR source should produce a multi-rendition ladder");
            Assert.All(rungs, r => Assert.True(r.Height <= 720, "no rung may exceed the source height (no upscale)"));
            Assert.Equal(720, rungs.Max(r => r.Height));
        }

        [Fact]
        public void Vr_ladder_caps_at_2160_and_never_upscales_beyond_source()
        {
            // MVP cap: even an absurdly tall (8K+) source tops out at 2160 — the deferred 2880/3840/4320
            // rungs must NOT appear (OOM/multi-hour risk on the VPS).
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.VR, 100000);
            Assert.Equal(2160, rungs.Max(r => r.Height));               // capped at 2160, no phantom higher rung
            Assert.DoesNotContain(rungs, r => r.Height > 2160);
            Assert.True(rungs.Count >= 5, "the VR ladder should be several rungs deep up to the 2160 cap");
        }

        [Fact]
        public void Vr_ladder_uses_higher_bitrates_than_2d_at_the_same_heights()
        {
            var vr = HlsLadderTranscoder.SelectRungs(VideoFormat.VR, 2160);
            var twoD = HlsLadderTranscoder.SelectRungs(VideoFormat.TwoD, 2160);

            // Both cap at 2160 now; VR is distinguished by MUCH higher bitrate per rung (equirect on a sphere).
            Assert.Equal(twoD.Max(r => r.Height), vr.Max(r => r.Height));
            Assert.True(vr.First(r => r.Height == 2160).VBitrate > twoD.First(r => r.Height == 2160).VBitrate,
                "VR 2160 rung must carry a higher bitrate than the 2D 2160 rung");
            Assert.True(vr.First(r => r.Height == 1080).VBitrate > twoD.First(r => r.Height == 1080).VBitrate,
                "VR 1080 rung must carry a higher bitrate than the 2D 1080 rung");
        }

        [Fact]
        public void Vr_ladder_produces_a_multi_rendition_master_playlist()
        {
            // The ffmpeg args must emit a master.m3u8 whose var_stream_map has one entry per VR rung —
            // i.e. a genuine multi-rendition master (proved without invoking ffmpeg).
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.VR, 2160);
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("in.mp4", "/out", rungs, hasAudio: true, threads: 3);

            Assert.Contains("-master_pl_name master.m3u8", args);
            for (int i = 0; i < rungs.Count; i++)
                Assert.Contains($"v:{i},a:{i}", args);   // every rung is a variant in the master
            // full-frame preserved: height-only scale (width auto-even), no crop / v360 / reprojection.
            Assert.Contains($"scale=-2:{rungs.Last().Height}", args);
            Assert.DoesNotContain("v360", args);
            Assert.DoesNotContain("crop", args);
        }
    }
}
