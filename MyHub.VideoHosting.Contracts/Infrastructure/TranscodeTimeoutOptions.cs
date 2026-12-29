namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Hard wall-clock ceilings for the external media processes the transcode pipeline spawns.
    ///
    /// WHY: ffmpeg/ffprobe are external processes fed by untrusted uploads. A malformed (or malicious)
    /// file can make either one hang forever on a read that never completes — and because the Hangfire
    /// server runs with WorkerCount=2, two such uploads permanently occupy BOTH workers and the whole
    /// transcode pipeline stops dead with no error anywhere. A ceiling turns that silent freeze into a
    /// loud, recoverable job failure.
    ///
    /// Defaults are deliberately generous — they are a deadlock backstop, not a performance budget.
    /// A 2160p rung on the 4-core VPS is minutes-to-an-hour of honest work, so 120 minutes only ever
    /// trips on a genuinely stuck process; ffprobe reads container metadata and is sub-second in
    /// practice, so 120 seconds is already ~1000x headroom.
    ///
    /// Generous is right for the ENCODE, but wrong for every ffmpeg invocation: poster extraction is a
    /// single-frame decode that finishes in seconds, so letting it inherit the 120-minute encode ceiling
    /// means a hung thumbnail holds a Hangfire worker for two hours before the job gives up and publishes
    /// posterless anyway. Hence <see cref="ThumbnailTimeoutSeconds"/> — same mechanism, own ceiling,
    /// selected by <see cref="ThumbnailTimeoutKey"/> because the executable is "ffmpeg" either way.
    /// </summary>
    public class TranscodeTimeoutOptions
    {
        public const int DefaultFfprobeTimeoutSeconds = 120;
        public const int DefaultFfmpegTimeoutMinutes = 120;
        public const int DefaultThumbnailTimeoutSeconds = 300;

        /// <summary>
        /// Logical name a call site passes to <see cref="TimeoutFor"/> to ask for the thumbnail ceiling
        /// instead of the one its executable name would resolve to. Not an executable — the poster path
        /// runs plain "ffmpeg", which is exactly why the file name alone cannot tell the two apart.
        /// </summary>
        public const string ThumbnailTimeoutKey = "ffmpeg-thumbnail";

        public int FfprobeTimeoutSeconds { get; set; } = DefaultFfprobeTimeoutSeconds;
        public int FfmpegTimeoutMinutes { get; set; } = DefaultFfmpegTimeoutMinutes;

        /// <summary>
        /// Ceiling for single-frame poster extraction/normalisation. 300 seconds is ~2 orders of magnitude
        /// above a real extract (sub-second to a few seconds even for a 4K source over a slow seek) while
        /// still freeing the worker in minutes rather than hours when ffmpeg wedges on a malformed file.
        /// </summary>
        public int ThumbnailTimeoutSeconds { get; set; } = DefaultThumbnailTimeoutSeconds;

        /// <summary>
        /// The ceiling for a given invocation, or null when it is not one we cap. Resolution is name-keyed:
        /// an explicit <paramref name="timeoutKey"/> wins when it names a ceiling we know, otherwise the
        /// executable's file name decides. File-name matching ignores the directory and the extension
        /// (case-insensitive, ".exe" tolerated) so it holds whether the caller passes a bare "ffmpeg" — as
        /// the pipeline does, resolving via PATH — or an absolute path.
        ///
        /// An unrecognised key falls through to the executable name rather than uncapping the process: a
        /// typo in a call site must not silently remove the deadlock backstop.
        ///
        /// A non-positive configured value disables the timeout for that tool: an explicit, documented
        /// escape hatch for the one-off giant encode, not something any default path takes.
        /// </summary>
        public TimeSpan? TimeoutFor(string fileName, string? timeoutKey = null)
        {
            if (string.Equals(timeoutKey, ThumbnailTimeoutKey, StringComparison.OrdinalIgnoreCase))
                return ThumbnailTimeoutSeconds > 0 ? TimeSpan.FromSeconds(ThumbnailTimeoutSeconds) : null;

            var name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);

            if (string.Equals(name, "ffmpeg", StringComparison.OrdinalIgnoreCase))
                return FfmpegTimeoutMinutes > 0 ? TimeSpan.FromMinutes(FfmpegTimeoutMinutes) : null;

            if (string.Equals(name, "ffprobe", StringComparison.OrdinalIgnoreCase))
                return FfprobeTimeoutSeconds > 0 ? TimeSpan.FromSeconds(FfprobeTimeoutSeconds) : null;

            return null;
        }
    }
}
