using System.Linq;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// Extracts the meaningful failure line(s) from ffmpeg stderr. ffmpeg prints the real cause as an
    /// error-level line, THEN each rendition's libx264/aac encoder dumps dozens of statistics lines
    /// (mb-type histograms, "kb/s:..."), THEN the generic "Conversion failed!". A naive tail therefore
    /// captures only the stat dump + that generic line and LOSES the cause — which is exactly how a mux
    /// failure surfaced in the DB as "...kb/s:57098.64 / Conversion failed!" with the actual reason
    /// invisible. This filters the statistics/progress noise, then prefers a SPECIFIC cause line over the
    /// bare generic marker so the message names the failure (e.g. the mux / "map stream" / write-header
    /// error). Shared by the HLS transcoder and the thumbnail generator so both surface the real error.
    /// </summary>
    internal static class FfmpegStderr
    {
        // Encoder statistics + progress meters: never a failure cause, and (crucially) they FOLLOW the
        // real error in ffmpeg's output. Whole per-rendition encoder summary blocks are "[libx264 @ ..]"
        // / "[aac @ ..]" prefixed, so dropping by prefix removes the entire block (incl. the "kb/s:" tail).
        private static readonly Regex NoiseRegex = new(
            @"^\[(lib)?x26[45]\b"          // [libx264 ..] / [libx265 ..] / [x264 ..] per-rendition summary
            + @"|^\[(lib)?(aac|fdk_aac|mp3lame|opus|vorbis)\b" // audio encoder summary block
            + @"|kb/s:"                    // bitrate summary tail (belt-and-braces)
            + @"|^frame=\s*\d"             // "frame=  100 fps=.. size=.. time=.. bitrate=.." progress meter
            + @"|^size=\s*\d"              // alternate progress meter
            + @"|^video:\d.*muxing overhead", // final "video:XkB audio:YkB .. muxing overhead:..%" line
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Vocabulary of a failure — specific causes plus generic terminal markers.
        private static readonly Regex ErrorRegex = new(
            @"error|invalid|failed|unable|could not|cannot|no such|not supported|denied|permission"
            + @"|overflow|underflow|corrupt|does not|mismatch|not divisible|too (high|large|many)"
            + @"|-22|einval|write header|write trailer|muxer|map stream|no space|conversion failed"
            + @"|immediate exit|terminating",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static string Extract(string stderr)
        {
            if (string.IsNullOrWhiteSpace(stderr)) return "(no stderr captured)";

            var lines = stderr.Replace('\r', '\n')
                .Split('\n', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
                .Where(l => !NoiseRegex.IsMatch(l))
                .ToList();

            var errors = lines.Where(l => ErrorRegex.IsMatch(l)).Distinct().ToList();
            if (errors.Count > 0)
            {
                // Prefer lines that NAME a cause over the bare generic terminal markers ("Conversion
                // failed!", "Terminating..."), so a mux/map/header error isn't hidden behind them. Keep a
                // generic marker only when it's the only thing ffmpeg gave us.
                var specific = errors.Where(l => !IsGenericMarker(l)).ToList();
                var chosen = specific.Count > 0 ? specific : errors;
                return Tail(string.Join(" | ", chosen.TakeLast(4)), 1500);
            }

            // No recognizable error vocabulary — fall back to the last non-noise lines (still not stats).
            return lines.Count > 0 ? Tail(string.Join(" | ", lines.TakeLast(4)), 1500) : "(no stderr captured)";
        }

        // Generic terminal markers that report THAT ffmpeg failed but not WHY.
        private static bool IsGenericMarker(string line) =>
            line.StartsWith("Conversion failed", System.StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Terminating", System.StringComparison.OrdinalIgnoreCase);

        internal static string Tail(string s, int n) => string.IsNullOrEmpty(s) ? s : (s.Length <= n ? s : s.Substring(s.Length - n));
    }
}
