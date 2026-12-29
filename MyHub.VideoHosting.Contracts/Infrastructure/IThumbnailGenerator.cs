using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Produces a poster JPEG for a video: either a frame extracted from the source video, or a
    /// re-encoded/normalized creator-uploaded image. Throws (with the real ffmpeg error) on failure;
    /// the caller decides whether that's fatal (it is not for the transcode — the video still publishes).
    /// </summary>
    public interface IThumbnailGenerator
    {
        /// <summary>Extract a representative frame (~10% in, to avoid black openings) as a JPEG at outputJpgPath.</summary>
        Task GenerateFromVideoAsync(string sourcePath, string outputJpgPath, int? durationSeconds, CancellationToken ct);

        /// <summary>Re-encode a creator-uploaded image (jpg/png/webp) to a normalized JPEG at outputJpgPath.</summary>
        Task NormalizeImageAsync(string inputImagePath, string outputJpgPath, CancellationToken ct);
    }
}
