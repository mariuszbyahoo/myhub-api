using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// Diagnostic facts about the source's first video stream (codec, pixel format, size, bit depth), logged
    /// at transcode start and quoted in a non-retryable failure, so an unusual input is diagnosable from the
    /// logs alone. Every field is optional: a probe that returns nothing must never fail the transcode.
    /// </summary>
    internal sealed record SourceVideoInfo(string? CodecName, string? PixFmt, int? Width, int? Height, int? BitDepth)
    {
        internal static readonly SourceVideoInfo Unknown = new(null, null, null, null, null);

        internal bool IsEmpty => CodecName == null && PixFmt == null;

        // ffprobe args producing "key=value" lines for the fields parsed by FromFfprobe.
        internal static string ProbeArgs(string sourcePath) =>
            $"-v error -select_streams v:0 -show_entries stream=codec_name,pix_fmt,width,height,bits_per_raw_sample " +
            $"-of default=noprint_wrappers=1 \"{sourcePath}\"";

        internal static SourceVideoInfo FromFfprobe(string? stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout)) return Unknown;
            var kv = stdout.Replace('\r', '\n').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.Split('=', 2))
                .Where(p => p.Length == 2)
                .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First()[1], StringComparer.OrdinalIgnoreCase);

            string? Str(string key) => kv.TryGetValue(key, out var v) && v.Length > 0 && v != "N/A" ? v : null;
            int? Int(string key) => int.TryParse(Str(key), out var i) && i > 0 ? i : null;

            var pixFmt = Str("pix_fmt");
            return new SourceVideoInfo(Str("codec_name"), pixFmt, Int("width"), Int("height"),
                Int("bits_per_raw_sample") ?? BitDepthFromPixFmt(pixFmt));
        }

        // Fallback when no probe data is available: ffmpeg's own input dump, e.g.
        // "Stream #0:0[0x1](und): Video: hevc (Main 4:2:2 10) (hvc1 / 0x31637668), yuv422p10le(tv, progressive), 320x240 [SAR 1:1 DAR 4:3], ..."
        private static readonly Regex StderrVideoStreamRegex = new(
            @"Stream #\d+:\d+.*?: Video: (?<codec>[A-Za-z0-9_]+)[^,\r\n]*, (?<pix>[a-z0-9_]+)[(,][^\r\n]*?(?<w>\d{2,5})x(?<h>\d{2,5})",
            RegexOptions.Compiled);

        internal static SourceVideoInfo FromFfmpegStderr(string? stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return Unknown;
            var m = StderrVideoStreamRegex.Match(stderr);
            if (!m.Success) return Unknown;
            var pixFmt = m.Groups["pix"].Value;
            return new SourceVideoInfo(m.Groups["codec"].Value, pixFmt,
                int.Parse(m.Groups["w"].Value), int.Parse(m.Groups["h"].Value), BitDepthFromPixFmt(pixFmt));
        }

        // bits_per_raw_sample is "N/A" for many codecs (HEVC included), so derive it from the pixel format:
        // a trailing per-component "p10le"/"gray12be"/"p010le" names the depth; the plain planar/packed
        // formats are 8-bit. Anything else (packed rgb48le etc.) is reported as unknown rather than guessed.
        internal static int? BitDepthFromPixFmt(string? pixFmt)
        {
            if (string.IsNullOrEmpty(pixFmt)) return null;
            var m = Regex.Match(pixFmt, @"(?:p|gray|^p0)(\d{2})(le|be)$");
            if (m.Success) return int.Parse(m.Groups[1].Value);
            return Regex.IsMatch(pixFmt, @"^(yuvj?\d{3}p|yuva\d{3}p|nv12|nv21|gray|rgb24|bgr24|rgba|bgra|argb|abgr)$") ? 8 : null;
        }

        public override string ToString() =>
            $"codec={CodecName ?? "?"}, pix_fmt={PixFmt ?? "?"}, size={(Width is { } w && Height is { } h ? $"{w}x{h}" : "?")}, " +
            $"bit_depth={(BitDepth is { } d ? d.ToString() : "?")}";
    }
}
