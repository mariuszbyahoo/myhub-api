using System.Linq;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Infrastructure.Video;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Guards the 360p weak-network floor rung (prepended to BOTH ladders as the new lowest). Confirms it
    /// is the universal floor for any source ≥360p, that a sub-360 source falls back to it, that it lands
    /// at index 0 (v0) with its floor bitrate, and that the data-driven builder flows the extra rung with
    /// no hardcoded count.
    /// </summary>
    public class HlsLadderLowRungTests
    {
        [Theory]
        [InlineData(VideoFormat.TwoD)]
        [InlineData(VideoFormat.VR)]
        public void Rung360_is_the_lowest_and_first_for_any_source_at_or_above_it(VideoFormat fmt)
        {
            var rungs = HlsLadderTranscoder.SelectRungs(fmt, 720);
            Assert.Equal(360, rungs[0].Height);                                   // v0 = 360
            Assert.Equal(new[] { 360, 480, 720 }, rungs.Select(r => r.Height).ToArray());
            Assert.True(rungs[0].VBitrate <= 900, "the floor rung must carry a genuinely low bitrate");
        }

        [Theory]
        [InlineData(VideoFormat.TwoD)]
        [InlineData(VideoFormat.VR)]
        public void Sub_360_source_falls_back_to_the_single_360_floor(VideoFormat fmt)
        {
            // Below the lowest rung -> the "if empty" fallback yields ladder[0], which is now 360p.
            var rungs = HlsLadderTranscoder.SelectRungs(fmt, 240);
            Assert.Single(rungs);
            Assert.Equal(360, rungs[0].Height);
        }

        [Fact]
        public void Rung360_bitrate_is_the_2D_floor_and_the_VR_floor_is_higher()
        {
            var twoD = HlsLadderTranscoder.SelectRungs(VideoFormat.TwoD, 360).Single();
            var vr = HlsLadderTranscoder.SelectRungs(VideoFormat.VR, 360).Single();
            Assert.Equal(360, twoD.Height);
            Assert.Equal(600, twoD.VBitrate);                       // 2D floor ~0.6 Mbps
            Assert.Equal(900, vr.VBitrate);                         // VR floor a touch higher
            Assert.True(vr.VBitrate > twoD.VBitrate);
        }

        [Fact]
        public void Builder_emits_360_as_v0_and_stays_count_driven()
        {
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.TwoD, 1080);   // -> 360,480,720,1080
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/s.mp4", "/o", rungs, hasAudio: true, threads: 3);

            Assert.Equal(4, rungs.Count);
            Assert.Equal(360, rungs[0].Height);
            Assert.Contains("[0:v]split=4", args);                  // count-driven, no hardcoded 5
            Assert.Contains("[s0]scale=-2:360", args);              // v0 downscales/encodes at 360
            Assert.Contains("-b:v:0 600k -maxrate:v:0 800k -bufsize:v:0 1200k", args);
            Assert.Contains("-var_stream_map \"v:0,a:0 v:1,a:1 v:2,a:2 v:3,a:3\"", args);
            // GOP/keyint identical so the 360p segments stay aligned with the other rungs.
            Assert.Contains("-g 48 -keyint_min 48", args);
            Assert.Contains("-sc_threshold 0", args);
        }
    }
}
