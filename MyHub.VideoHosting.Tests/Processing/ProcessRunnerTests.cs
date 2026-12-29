using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Infrastructure;
using Xunit;

namespace MyHub.VideoHosting.Tests.Processing
{
    // ProcessRunner wraps System.Diagnostics.Process directly, so it is exercised against a REAL but
    // harmless OS shell command (never ffmpeg) — portable across the Windows dev box and the Linux CI
    // runner. Covers exit-code + stderr capture, the per-line stderr callback (and swallowed callback
    // exceptions), and cancellation-kill.
    public class ProcessRunnerTests
    {
        private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        // Returns (fileName, arguments) for a shell command that writes each given line to stderr and exits
        // with the given code.
        private static (string file, string args) Shell(int exitCode, params string[] stderrLines)
        {
            if (IsWindows)
            {
                var echoes = string.Join(" & ", Array.ConvertAll(stderrLines, l => $"echo {l} 1>&2"));
                var body = stderrLines.Length > 0 ? $"{echoes} & exit {exitCode}" : $"exit {exitCode}";
                return ("cmd.exe", $"/c \"{body}\"");
            }
            else
            {
                var echoes = string.Join("; ", Array.ConvertAll(stderrLines, l => $"echo {l} 1>&2"));
                var body = stderrLines.Length > 0 ? $"{echoes}; exit {exitCode}" : $"exit {exitCode}";
                return ("/bin/sh", $"-c \"{body}\"");
            }
        }

        [Fact]
        public async Task Captures_exit_code_and_stderr()
        {
            var (file, args) = Shell(3, "ERRLINE_ONE", "ERRLINE_TWO");
            var (exit, stderr) = await new ProcessRunner().RunAsync(file, args, CancellationToken.None);

            Assert.Equal(3, exit);
            Assert.Contains("ERRLINE_ONE", stderr);
            Assert.Contains("ERRLINE_TWO", stderr);
        }

        [Fact]
        public async Task Zero_exit_for_a_clean_command()
        {
            var (file, args) = Shell(0);
            var (exit, _) = await new ProcessRunner().RunAsync(file, args, CancellationToken.None);
            Assert.Equal(0, exit);
        }

        [Fact]
        public async Task Invokes_the_stderr_callback_per_line()
        {
            var (file, args) = Shell(0, "LINE_A", "LINE_B");
            var seen = new List<string>();
            await new ProcessRunner().RunAsync(file, args, CancellationToken.None, line => { seen.Add(line); return Task.CompletedTask; });

            Assert.Contains(seen, l => l.Contains("LINE_A"));
            Assert.Contains(seen, l => l.Contains("LINE_B"));
        }

        [Fact]
        public async Task A_throwing_stderr_callback_does_not_kill_the_run()
        {
            var (file, args) = Shell(0, "SOME_LINE");
            // The callback throws; RunAsync must swallow it and still return the exit code cleanly.
            var (exit, _) = await new ProcessRunner().RunAsync(file, args, CancellationToken.None,
                _ => throw new InvalidOperationException("callback boom"));
            Assert.Equal(0, exit);
        }

        [Fact]
        public async Task Cancellation_kills_the_process()
        {
            // A command that would run for ~30s; cancel shortly after start and assert it unblocks quickly.
            var (file, args) = Sleeper();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ProcessRunner().RunAsync(file, args, cts.Token));
        }

        // A command that would run for ~30s — long enough that the assertions below can only pass if the
        // runner actually killed it.
        private static (string file, string args) Sleeper() => IsWindows
            ? ("cmd.exe", "/c \"ping -n 30 127.0.0.1 >nul\"")
            : ("/bin/sh", "-c \"sleep 30\"");

        // The timeout is keyed off the executable NAME, so these drive it through the real resolution path
        // by pretending the harmless shell command is ffmpeg/ffprobe. Sub-second values keep CI fast; the
        // shipped defaults (120s / 120min) are asserted separately below.
        private static ProcessRunner RunnerWithTimeouts(int ffprobeSeconds, int ffmpegMinutes) =>
            new(new TranscodeTimeoutOptions { FfprobeTimeoutSeconds = ffprobeSeconds, FfmpegTimeoutMinutes = ffmpegMinutes });

        // The ceiling is keyed off the executable NAME, so to drive the real resolution path we put a
        // harmless long-sleeping executable in a file literally named "ffprobe" and run that.
        // Returns its path plus the args that make it sleep ~30s.
        private static (string file, string args) FakeProbeThatHangs(string dir) => FakeHangingExecutable(dir, "ffprobe");

        // Windows: a copy of PING.EXE (a .cmd won't do — CreateProcess can't launch one directly with
        // UseShellExecute=false). Unix: a sh script that execs sleep. Copying /bin/sleep is NOT an option —
        // since Ubuntu 25.10 it is a symlink into the multicall rust-coreutils binary, which dispatches on its
        // own file name, so a copy named "ffprobe" just prints "unknown program" and exits 1 (KAN-200).
        private static (string file, string args) FakeHangingExecutable(string dir, string name)
        {
            // OperatingSystem.IsWindows() rather than the IsWindows field so the platform-compatibility
            // analyzer can see that SetUnixFileMode is unreachable on Windows.
            if (OperatingSystem.IsWindows())
            {
                var exe = Path.Combine(dir, name + ".exe");
                File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
                return (exe, "-n 30 127.0.0.1");
            }

            var target = Path.Combine(dir, name);
            // exec, so the runner's kill lands on sleep itself rather than on an orphaning parent shell.
            File.WriteAllText(target, "#!/bin/sh\nexec sleep \"$@\"\n");
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return (target, "30");
        }

        [Fact]
        public async Task A_hung_ffprobe_is_killed_at_the_ceiling_and_reported_as_a_timeout()
        {
            var dir = Path.Combine(Path.GetTempPath(), "myhub-timeout-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var (file, args) = FakeProbeThatHangs(dir);
                var runner = RunnerWithTimeouts(ffprobeSeconds: 1, ffmpegMinutes: 120);
                var sw = System.Diagnostics.Stopwatch.StartNew();

                var ex = await Assert.ThrowsAsync<ProcessTimeoutException>(() =>
                    runner.RunAsync(file, args, CancellationToken.None));

                sw.Stop();
                // Killed at the 1s ceiling rather than left to run its full 30s.
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed} — process was not killed at the deadline");
                Assert.Equal(TimeSpan.FromSeconds(1), ex.Timeout);
                Assert.Contains("timeout", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public async Task Caller_cancellation_is_reported_as_cancellation_not_as_a_timeout()
        {
            // Shutdown must stay distinguishable from a bad upload: the job layer retries/recovers one and
            // terminally fails the other, so the exception type must not blur them.
            var dir = Path.Combine(Path.GetTempPath(), "myhub-cancel-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var (file, args) = FakeProbeThatHangs(dir);
                var runner = RunnerWithTimeouts(ffprobeSeconds: 120, ffmpegMinutes: 120);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

                var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runner.RunAsync(file, args, cts.Token));

                Assert.IsNotType<ProcessTimeoutException>(ex);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public async Task RunCapturingStdoutAsync_returns_stdout_for_probe_style_calls()
        {
            var (file, args) = IsWindows
                ? ("cmd.exe", "/c \"echo 1080\"")
                : ("/bin/sh", "-c \"echo 1080\"");

            var (exit, stdout, _) = await new ProcessRunner().RunCapturingStdoutAsync(file, args, CancellationToken.None);

            Assert.Equal(0, exit);
            Assert.Contains("1080", stdout);
        }

        [Theory]
        // The shipped defaults, and the documented "0 disables" escape hatch.
        [InlineData("ffmpeg", 120 * 60)]
        [InlineData("ffprobe", 120)]
        [InlineData("/usr/bin/ffmpeg", 120 * 60)]
        [InlineData("ffmpeg.exe", 120 * 60)]
        [InlineData("FFprobe", 120)]
        public void Default_ceilings_apply_to_ffmpeg_and_ffprobe_however_they_are_named(string fileName, int expectedSeconds)
        {
            var timeout = new TranscodeTimeoutOptions().TimeoutFor(fileName);
            Assert.NotNull(timeout);
            Assert.Equal(expectedSeconds, (int)timeout!.Value.TotalSeconds);
        }

        [Fact]
        public void Unrelated_executables_are_not_capped()
        {
            Assert.Null(new TranscodeTimeoutOptions().TimeoutFor("cmd.exe"));
            Assert.Null(new TranscodeTimeoutOptions().TimeoutFor("/bin/sh"));
        }

        [Fact]
        public void A_non_positive_configured_value_disables_the_ceiling()
        {
            var opts = new TranscodeTimeoutOptions { FfmpegTimeoutMinutes = 0, FfprobeTimeoutSeconds = -1 };
            Assert.Null(opts.TimeoutFor("ffmpeg"));
            Assert.Null(opts.TimeoutFor("ffprobe"));
        }

        // ---- thumbnail ceiling (KAN-33) ----------------------------------------------------------------
        // Poster extraction runs the same "ffmpeg" binary as a ladder rung, so the ONLY thing separating a
        // seconds-long frame grab from the two-hour encode budget is the explicit key. These pin the
        // precedence: key beats name, name still wins when no key is given, an unknown key never uncaps.

        [Fact]
        public void The_thumbnail_key_selects_its_own_ceiling_instead_of_the_ffmpeg_one()
        {
            var timeout = new TranscodeTimeoutOptions().TimeoutFor("ffmpeg", TranscodeTimeoutOptions.ThumbnailTimeoutKey);
            Assert.Equal(TimeSpan.FromSeconds(300), timeout);
        }

        [Fact]
        public void The_thumbnail_ceiling_is_configurable_independently_of_the_encode_ceiling()
        {
            var opts = new TranscodeTimeoutOptions { ThumbnailTimeoutSeconds = 42 };
            Assert.Equal(TimeSpan.FromSeconds(42), opts.TimeoutFor("ffmpeg", TranscodeTimeoutOptions.ThumbnailTimeoutKey));
            // The main transcode ceiling is untouched by the new key — the acceptance criterion of KAN-33.
            Assert.Equal(TimeSpan.FromMinutes(120), opts.TimeoutFor("ffmpeg"));
        }

        [Fact]
        public void A_non_positive_thumbnail_value_disables_only_the_thumbnail_ceiling()
        {
            var opts = new TranscodeTimeoutOptions { ThumbnailTimeoutSeconds = 0 };
            Assert.Null(opts.TimeoutFor("ffmpeg", TranscodeTimeoutOptions.ThumbnailTimeoutKey));
            Assert.Equal(TimeSpan.FromMinutes(120), opts.TimeoutFor("ffmpeg"));
            Assert.Equal(TimeSpan.FromSeconds(120), opts.TimeoutFor("ffprobe"));
        }

        [Theory]
        [InlineData("FFMPEG-THUMBNAIL")]
        [InlineData("ffmpeg-thumbnail")]
        public void The_thumbnail_key_matches_case_insensitively(string key)
        {
            Assert.Equal(TimeSpan.FromSeconds(300), new TranscodeTimeoutOptions().TimeoutFor("ffmpeg", key));
        }

        [Fact]
        public void An_unrecognised_key_falls_back_to_the_executable_name_rather_than_uncapping()
        {
            var opts = new TranscodeTimeoutOptions();
            Assert.Equal(TimeSpan.FromMinutes(120), opts.TimeoutFor("ffmpeg", "typo-key"));
            Assert.Equal(TimeSpan.FromSeconds(120), opts.TimeoutFor("ffprobe", "typo-key"));
            Assert.Null(opts.TimeoutFor("cmd.exe", "typo-key"));
        }

        [Fact]
        public async Task A_hung_thumbnail_ffmpeg_is_killed_at_the_thumbnail_ceiling_not_the_encode_one()
        {
            // End-to-end through the runner: the fake binary is literally named "ffmpeg", so if the key were
            // ignored the 120-minute encode ceiling would apply and this test would hang for the full 30s
            // sleep instead of being killed after 1s.
            var dir = Path.Combine(Path.GetTempPath(), "myhub-thumb-timeout-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var (file, args) = FakeFfmpegThatHangs(dir);
                var runner = new ProcessRunner(new TranscodeTimeoutOptions
                {
                    FfmpegTimeoutMinutes = 120,   // untouched — would never trip within this test
                    ThumbnailTimeoutSeconds = 1
                });
                var sw = System.Diagnostics.Stopwatch.StartNew();

                var ex = await Assert.ThrowsAsync<ProcessTimeoutException>(() =>
                    runner.RunAsync(file, args, CancellationToken.None,
                        timeoutKey: TranscodeTimeoutOptions.ThumbnailTimeoutKey));

                sw.Stop();
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed} — the encode ceiling was used, not the thumbnail one");
                Assert.Equal(TimeSpan.FromSeconds(1), ex.Timeout);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        // Same trick as FakeProbeThatHangs, but named "ffmpeg" so the executable-name path would resolve
        // the ENCODE ceiling — which is exactly what the thumbnail key has to override.
        private static (string file, string args) FakeFfmpegThatHangs(string dir) => FakeHangingExecutable(dir, "ffmpeg");
    }
}
