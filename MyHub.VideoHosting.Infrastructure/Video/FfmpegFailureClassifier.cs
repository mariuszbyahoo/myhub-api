using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// Decides whether a failed ffmpeg run is DETERMINISTIC (the same input fails the same way on every
    /// attempt, so retrying is pointless) or possibly transient (I/O, a killed process, a full disk), which
    /// keeps the normal retry. Only the signatures below are treated as deterministic; anything unrecognised
    /// defaults to retryable, so a misclassification costs one wasted retry, never a lost good video.
    /// </summary>
    internal static class FfmpegFailureClassifier
    {
        // Encoder-open failures (a source pix_fmt/profile the encoder rejects — the 4:2:2 10-bit case, KAN-143),
        // a missing encoder in the build, and an input ffmpeg cannot parse at all.
        private static readonly Regex DeterministicRegex = new(
            @"Could not open encoder"
            + @"|Error while opening encoder"
            + @"|Unknown encoder"
            + @"|Invalid data found when processing input",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "Invalid argument" (-22/EINVAL) is only deterministic in the encoder-open phase. ffmpeg tags those
        // lines with the output-stream/encoder context ("[vost#0:0/libx264 ..]", "[enc:libx264 ..]"); a bare
        // EINVAL from e.g. a muxer write is not assumed to be.
        private static readonly Regex EncoderInvalidArgumentRegex = new(
            @"^\[(vost#|enc:).*Invalid argument",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Multiline);

        internal static bool IsNonRetryable(string? stderr) =>
            !string.IsNullOrEmpty(stderr)
            && (DeterministicRegex.IsMatch(stderr) || EncoderInvalidArgumentRegex.IsMatch(stderr.Replace('\r', '\n')));
    }
}
