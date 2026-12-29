namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Thrown when an external media process (ffmpeg/ffprobe) exceeded its hard timeout and was killed.
    ///
    /// Deliberately NOT an OperationCanceledException: a timeout is a job FAILURE that must surface as a
    /// terminal Failed status with a readable cause, whereas cancellation means the host is shutting down
    /// and the job should be recovered and re-run untouched. Callers distinguish the two by type.
    /// </summary>
    public class ProcessTimeoutException : Exception
    {
        public string FileName { get; }
        public TimeSpan Timeout { get; }

        public ProcessTimeoutException(string fileName, TimeSpan timeout)
            : base($"{fileName} exceeded its hard timeout of {Describe(timeout)} and was killed (process tree terminated).")
        {
            FileName = fileName;
            Timeout = timeout;
        }

        private static string Describe(TimeSpan timeout) =>
            timeout.TotalMinutes >= 1
                ? $"{timeout.TotalMinutes:0.##} minute(s)"
                : $"{timeout.TotalSeconds:0.##} second(s)";
    }
}
