namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Thread cap for the ffmpeg HLS ladder encode.
    ///
    /// WHY: ffmpeg runs in-process with the API (there is no separate transcode worker container), and
    /// left to itself it sizes every thread pool — decoder, filter graph, each libx264 encoder — to the
    /// full core count. Two concurrent Hangfire jobs (WorkerCount=2) can then saturate every core and
    /// starve the request pipeline in the same container. On the 4-core prod box that is survivable; on
    /// a 1–2 core VPS it is an outage for the duration of the encode.
    ///
    /// Sibling of <see cref="TranscodeTimeoutOptions"/> (same configuration precedence: flat
    /// TRANSCODE_FFMPEG_THREADS env var, then nested Transcode:FfmpegThreads, then the default). It is a
    /// separate dial from WorkerCount: that bounds how many encodes run at once, this bounds how wide
    /// each one is allowed to go.
    ///
    /// What it does NOT do: -threads is per thread pool, not a CPU reservation. The OS can still schedule
    /// ffmpeg on every core; the cap only stops ffmpeg from asking for all of them at once.
    /// </summary>
    public class TranscodeThreadOptions
    {
        /// <summary>
        /// Configured value meaning "not set — use <see cref="DefaultFfmpegThreads"/>". Any non-positive
        /// value is treated the same way, so a deploy can pass the variable through unconditionally with
        /// 0 as its fallback instead of an empty string.
        /// </summary>
        public const int AutoFfmpegThreads = 0;

        /// <summary>
        /// One core fewer than the machine has, floored at 1: the 4-core prod box keeps 3 (unaffected in
        /// practice), a 2-core box keeps a core for the API, and a 1-core box still gets a working encode.
        /// </summary>
        public static int DefaultFfmpegThreads => DefaultFor(Environment.ProcessorCount);

        public int FfmpegThreads { get; set; } = AutoFfmpegThreads;

        /// <summary>The value actually passed to ffmpeg's -threads.</summary>
        public int ResolvedFfmpegThreads => FfmpegThreads > 0 ? FfmpegThreads : DefaultFfmpegThreads;

        // Split out so the floor is testable independently of the machine running the tests.
        public static int DefaultFor(int processorCount) => Math.Max(1, processorCount - 1);
    }
}
