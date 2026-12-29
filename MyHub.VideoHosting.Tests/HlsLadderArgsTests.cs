using System.Collections.Generic;
using MyHub.VideoHosting.Infrastructure.Video;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Guards the silent-source (no-audio) transcode fix. A source with no audio stream must produce a
    /// VIDEO-ONLY HLS ladder — the maps, the audio codec, and the -var_stream_map must all agree, or
    /// ffmpeg fails with "Unable to map stream at a:0" -> "Could not write header" -> exit 234.
    /// </summary>
    public class HlsLadderArgsTests
    {
        private static readonly List<(int Height, int VBitrate, int MaxRate, int BufSize)> Rungs = new()
        {
            (480, 1400, 1600, 2100),
            (720, 2800, 3200, 4200),
            (1080, 5000, 5500, 7500),
        };

        [Fact]
        public void SilentSource_NoAudioInMapsCodecOrVarStreamMap()
        {
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/src.mp4", "/out", Rungs, hasAudio: false, threads: 3);

            // var_stream_map must be video-only, and must NOT reference any audio stream.
            Assert.Contains("-var_stream_map \"v:0 v:1 v:2\"", args);
            Assert.DoesNotContain("a:0", args);
            Assert.DoesNotContain("-c:a", args);
            Assert.DoesNotContain("-map 0:a", args);
            // Video ladder is still fully present.
            Assert.Contains("-b:v:2 5000k", args);
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(args, @"-map ""\[v\do\]""").Count);
        }

        [Fact]
        public void SourceWithAudio_PairsAudioPerVariant()
        {
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/src.mp4", "/out", Rungs, hasAudio: true, threads: 3);

            Assert.Contains("-var_stream_map \"v:0,a:0 v:1,a:1 v:2,a:2\"", args);
            Assert.Contains("-c:a aac -b:a 128k -ac 2", args);
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(args, @"-map 0:a:0\?").Count);
        }
    }
}
