using MyHub.VideoHosting.Contracts.Infrastructure;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// ffmpeg-based poster generator. Reuses the shared IProcessRunner and surfaces the real ffmpeg
    /// error via FfmpegStderr (no in-process image library is used — ffmpeg does the decode/scale/encode).
    ///
    /// Both invocations pass TranscodeTimeoutOptions.ThumbnailTimeoutKey so they get the short poster
    /// ceiling instead of the encode's: the executable is "ffmpeg" here as well, so the runner cannot tell
    /// a one-frame extract from a full ladder rung by name alone.
    /// </summary>
    public class ThumbnailGenerator : IThumbnailGenerator
    {
        private readonly IProcessRunner _proc;

        public ThumbnailGenerator(IProcessRunner proc)
        {
            _proc = proc;
        }

        public async Task GenerateFromVideoAsync(string sourcePath, string outputJpgPath, int? durationSeconds, CancellationToken ct)
        {
            // Seek ~10% in (never past the last second) so we don't grab a black/fade-in opening frame.
            var seek = durationSeconds is > 0
                ? Math.Clamp((int)(durationSeconds.Value * 0.10), 0, Math.Max(0, durationSeconds.Value - 1))
                : 1;
            // -ss before -i = fast input seek; one frame; downscale to <=640 wide (even height, no upscale).
            var args = $"-y -ss {seek} -i \"{sourcePath}\" -frames:v 1 -vf \"scale='min(640,iw)':-2\" -q:v 3 -f image2 \"{outputJpgPath}\"";
            var (exit, stderr) = await _proc.RunAsync("ffmpeg", args, ct,
                timeoutKey: TranscodeTimeoutOptions.ThumbnailTimeoutKey);
            if (exit != 0 || !File.Exists(outputJpgPath))
                throw new InvalidOperationException($"thumbnail frame-extract ffmpeg exited {exit}: {FfmpegStderr.Extract(stderr)}");
        }

        public async Task NormalizeImageAsync(string inputImagePath, string outputJpgPath, CancellationToken ct)
        {
            var args = $"-y -i \"{inputImagePath}\" -vf \"scale='min(640,iw)':-2\" -q:v 3 -f image2 \"{outputJpgPath}\"";
            var (exit, stderr) = await _proc.RunAsync("ffmpeg", args, ct,
                timeoutKey: TranscodeTimeoutOptions.ThumbnailTimeoutKey);
            if (exit != 0 || !File.Exists(outputJpgPath))
                throw new InvalidOperationException($"thumbnail normalize ffmpeg exited {exit}: {FfmpegStderr.Extract(stderr)}");
        }
    }
}
