namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    /// <summary>
    /// Thrown when ffmpeg failed in a way that is a property of the INPUT (the encoder cannot be opened for
    /// this source, an unknown encoder, an unreadable container) rather than of the moment it ran. Re-running
    /// the same command on the same file fails the same way, so a retry only burns CPU and delays the
    /// Failed status: the job treats this, like <see cref="ProcessTimeoutException"/>, as terminal on the
    /// first attempt. Transient failures (I/O, storage, a killed process) stay ordinary exceptions and keep
    /// the normal retry.
    /// </summary>
    public class NonRetryableTranscodeException : Exception
    {
        public NonRetryableTranscodeException(string message) : base(message) { }
    }
}
