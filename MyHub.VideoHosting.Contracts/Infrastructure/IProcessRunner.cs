namespace MyHub.VideoHosting.Contracts.Infrastructure
{
    public interface IProcessRunner
    {
        /// <summary>
        /// Runs a process and returns its exit code and stderr output.
        /// </summary>
        /// <param name="onStderrLine">Optional callback invoked for each stderr line. Exceptions are caught and swallowed.</param>
        /// <param name="timeoutKey">
        /// Optional logical ceiling name (e.g. <see cref="TranscodeTimeoutOptions.ThumbnailTimeoutKey"/>) for
        /// call sites whose executable name does not identify their ceiling — poster extraction runs the same
        /// "ffmpeg" as a full encode but must not inherit the encode's hours-long budget. Omit it and the
        /// ceiling is resolved from the executable name as usual.
        /// </param>
        /// <exception cref="ProcessTimeoutException">
        /// The process exceeded the hard timeout configured for it (see <see cref="TranscodeTimeoutOptions"/>)
        /// and its process tree was killed.
        /// </exception>
        Task<(int ExitCode, string Stderr)> RunAsync(string fileName, string arguments, CancellationToken ct, Func<string, Task>? onStderrLine = null, string? timeoutKey = null);

        /// <summary>
        /// Same as <see cref="RunAsync"/> but also captures stdout — for probe-style tools (ffprobe) whose
        /// answer comes back on stdout. Subject to the same hard timeout.
        /// </summary>
        /// <exception cref="ProcessTimeoutException">
        /// The process exceeded the hard timeout configured for it and its process tree was killed.
        /// </exception>
        Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(string fileName, string arguments, CancellationToken ct);
    }
}
