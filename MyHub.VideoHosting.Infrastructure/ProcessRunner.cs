using MyHub.VideoHosting.Contracts.Infrastructure;
using System.Diagnostics;
using System.Text;

namespace MyHub.VideoHosting.Infrastructure
{
    /// <summary>
    /// Runs the pipeline's external media processes. This is the single choke point through which every
    /// ffmpeg/ffprobe invocation passes, which is exactly why the hard timeout lives HERE rather than at
    /// each call site: a future call site gets the ceiling for free instead of having to remember it.
    ///
    /// See <see cref="TranscodeTimeoutOptions"/> for why the ceiling exists at all (untrusted uploads can
    /// hang ffmpeg forever and starve the 2-worker Hangfire pool).
    /// </summary>
    public class ProcessRunner : IProcessRunner
    {
        private readonly TranscodeTimeoutOptions _timeouts;

        // The parameterless default keeps the runner usable standalone (and in tests) with the shipped
        // defaults; the API registers it with the configured instance.
        public ProcessRunner(TranscodeTimeoutOptions? timeouts = null)
        {
            _timeouts = timeouts ?? new TranscodeTimeoutOptions();
        }

        public async Task<(int ExitCode, string Stderr)> RunAsync(
            string fileName, string arguments, CancellationToken ct,
            Func<string, Task>? onStderrLine = null, string? timeoutKey = null)
        {
            using var process = Start(fileName, arguments);
            using var deadline = new ProcessDeadline(process, _timeouts.TimeoutFor(fileName, timeoutKey), ct);

            // Drain stdout concurrently even though we discard it. Redirected pipes are finite: a process
            // that writes more than the buffer holds blocks forever on the write if nobody reads — a hang
            // with no timeout attribution and no error. Draining removes that failure mode entirely.
            var drainStdout = process.StandardOutput.ReadToEndAsync(deadline.Token);

            var stderrBuilder = new StringBuilder();
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync(deadline.Token)) != null)
                {
                    stderrBuilder.AppendLine(line);
                    if (onStderrLine != null)
                    {
                        try { await onStderrLine(line); }
                        catch { /* never let callback failure kill the process */ }
                    }
                }

                await process.WaitForExitAsync(deadline.Token);
                deadline.ThrowIfTripped(fileName);
            }
            catch (OperationCanceledException) when (deadline.TimedOut)
            {
                throw deadline.ToTimeoutException(fileName);
            }
            finally
            {
                // Always observe the drain task — on the failure paths it is cancelled/faulted and would
                // otherwise be an unobserved exception.
                await SwallowAsync(drainStdout);
            }

            return (process.ExitCode, stderrBuilder.ToString());
        }

        public async Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(
            string fileName, string arguments, CancellationToken ct)
        {
            using var process = Start(fileName, arguments);
            using var deadline = new ProcessDeadline(process, _timeouts.TimeoutFor(fileName), ct);

            // Both pipes are drained concurrently for the same reason as above — reading one to the end
            // before touching the other deadlocks as soon as the other fills its buffer.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(deadline.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync(deadline.Token);
                deadline.ThrowIfTripped(fileName);
            }
            catch (OperationCanceledException) when (deadline.TimedOut)
            {
                await SwallowAsync(stdoutTask);
                await SwallowAsync(stderrTask);
                throw deadline.ToTimeoutException(fileName);
            }

            return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
        }

        private static Process Start(string fileName, string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            return Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start process: {fileName}");
        }

        // Awaits a task purely for cleanup; a fault/cancellation here must not mask the real result.
        private static async Task SwallowAsync(Task task)
        {
            try { await task; } catch { /* ignored */ }
        }

        /// <summary>
        /// Ties a process to a wall-clock deadline: exposes a token that trips on either caller
        /// cancellation or the timeout, kills the whole process tree when it trips, and remembers which of
        /// the two it was so the caller can report a timeout as a failure and cancellation as a shutdown.
        /// </summary>
        private sealed class ProcessDeadline : IDisposable
        {
            private readonly CancellationTokenSource? _linked;
            private readonly CancellationTokenRegistration _killRegistration;
            private readonly CancellationToken _callerToken;
            private readonly TimeSpan? _timeout;

            public ProcessDeadline(Process process, TimeSpan? timeout, CancellationToken callerToken)
            {
                _callerToken = callerToken;
                _timeout = timeout;

                if (timeout.HasValue)
                {
                    _linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                    _linked.CancelAfter(timeout.Value);
                }

                Token = _linked?.Token ?? callerToken;

                _killRegistration = Token.Register(() => KillTree(process));
            }

            public CancellationToken Token { get; }

            /// <summary>
            /// True when the deadline tripped because of the timeout rather than caller cancellation. If
            /// the caller cancelled too, cancellation wins: a host shutdown must not be reported as a bad
            /// upload.
            /// </summary>
            public bool TimedOut => _linked is { IsCancellationRequested: true } && !_callerToken.IsCancellationRequested;

            public ProcessTimeoutException ToTimeoutException(string fileName) =>
                new(fileName, _timeout ?? TimeSpan.Zero);

            /// <summary>
            /// Enforces the outcome explicitly instead of relying on the pipe reads to throw. Killing a
            /// process CLOSES its redirected pipes cleanly, so the reads often just return end-of-stream
            /// and the run looks like an ordinary non-zero exit — which would let a timed-out encode be
            /// reported as a transient ffmpeg error and get retried, re-hanging the worker. Called on the
            /// success path so a killed process can never be mistaken for a completed one.
            /// </summary>
            public void ThrowIfTripped(string fileName)
            {
                if (TimedOut) throw ToTimeoutException(fileName);
                _callerToken.ThrowIfCancellationRequested();
            }

            // Kills the process AND its children: ffmpeg is often the parent of helper processes, and an
            // orphaned child keeps holding the temp files (and CPU) we are trying to reclaim. Never throws
            // — the process may have exited between the check and the kill, which is a no-op, not an error.
            private static void KillTree(Process process)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { /* already gone / not killable — nothing left to reclaim */ }
            }

            public void Dispose()
            {
                _killRegistration.Dispose();
                _linked?.Dispose();
            }
        }
    }
}
