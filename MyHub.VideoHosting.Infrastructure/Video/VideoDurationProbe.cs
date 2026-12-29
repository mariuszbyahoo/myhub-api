using System.Globalization;
using MyHub.VideoHosting.Contracts.Infrastructure;

namespace MyHub.VideoHosting.Infrastructure.Video
{
    /// <summary>
    /// Numeric video duration (KAN-157). ffprobe's container-level duration is used rather than the
    /// admin-typed free-text Length, which cannot drive a progress bar. Reading format=duration only parses
    /// the container header — it decodes no frames — so it spins up none of the decoder/filter/encoder
    /// thread pools that the KAN-112 TranscodeThreadOptions cap exists for. Every probe goes through
    /// IProcessRunner, so it inherits the hard timeout + process-tree kill.
    /// </summary>
    public class VideoDurationProbe : IVideoDurationProbe
    {
        private readonly IProcessRunner _proc;

        public VideoDurationProbe(IProcessRunner proc) => _proc = proc;

        public async Task<int?> ProbeFileAsync(string path, CancellationToken ct)
        {
            var (_, stdout, _) = await _proc.RunCapturingStdoutAsync("ffprobe", ProbeArgs(path), ct);
            return FromFfprobe(stdout);
        }

        public int? FromHlsMediaPlaylist(string playlistText) => SumHlsMediaPlaylist(playlistText);

        internal static string ProbeArgs(string path) =>
            $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{path}\"";

        // "12.345000\n" -> 12. "N/A", empty or non-positive -> null (the caller treats it as unknown).
        internal static int? FromFfprobe(string? stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout)) return null;
            var first = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) ? ToWholeSeconds(secs) : null;
        }

        // A VOD media playlist lists every segment with "#EXTINF:<seconds>[,<title>]" and ends with
        // #EXT-X-ENDLIST. A master playlist (only #EXT-X-STREAM-INF) or an unfinished one yields null.
        internal static int? SumHlsMediaPlaylist(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var lines = text.Replace('\r', '\n').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!lines.Any(l => l.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))) return null;

            double total = 0;
            var segments = 0;
            foreach (var line in lines.Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal)))
            {
                var value = line["#EXTINF:".Length..].Split(',', 2)[0].Trim();
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) || secs < 0) return null;
                total += secs;
                segments++;
            }
            return segments == 0 ? null : ToWholeSeconds(total);
        }

        // Rounded to the nearest second; any positive duration is at least 1 s so a sub-second clip is not
        // stored as 0 (which a client would read as "no duration").
        internal static int? ToWholeSeconds(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return null;
            if (seconds >= int.MaxValue) return null;
            return Math.Max(1, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
        }
    }
}
