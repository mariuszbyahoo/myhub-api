using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Infrastructure.Video;
using Xunit;

namespace MyHub.VideoHosting.Tests.Processing
{
    // ThumbnailGenerator builds the ffmpeg poster args and treats a non-zero exit (or a missing output
    // file) as a fail-loud error. The ffmpeg boundary is the injectable IProcessRunner, so this fakes it
    // (no real ffmpeg): asserts the seek/scale args and every success/failure branch.
    public class ThumbnailGeneratorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "thumb-tests-" + Guid.NewGuid().ToString("N"));
        public ThumbnailGeneratorTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private string Out => Path.Combine(_dir, "poster.jpg");

        [Fact]
        public async Task GenerateFromVideo_seeks_10_percent_in_and_scales_to_640()
        {
            var proc = new FakeProc { CreateOutput = true };
            await new ThumbnailGenerator(proc).GenerateFromVideoAsync("src.mp4", Out, durationSeconds: 100, CancellationToken.None);

            Assert.Equal("ffmpeg", proc.LastFile);
            Assert.Contains("-ss 10 ", proc.LastArgs);              // 10% of 100s
            Assert.Contains("scale='min(640,iw)':-2", proc.LastArgs);
            Assert.Contains("-frames:v 1", proc.LastArgs);
        }

        [Fact]
        public async Task GenerateFromVideo_defaults_seek_to_1_when_duration_unknown()
        {
            var proc = new FakeProc { CreateOutput = true };
            await new ThumbnailGenerator(proc).GenerateFromVideoAsync("src.mp4", Out, durationSeconds: null, CancellationToken.None);
            Assert.Contains("-ss 1 ", proc.LastArgs);
        }

        [Fact]
        public async Task GenerateFromVideo_throws_on_nonzero_exit()
        {
            var proc = new FakeProc { Exit = 1, Stderr = "x\nError: boom\n", CreateOutput = true };
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ThumbnailGenerator(proc).GenerateFromVideoAsync("src.mp4", Out, 100, CancellationToken.None));
            Assert.Contains("ffmpeg exited 1", ex.Message);
        }

        [Fact]
        public async Task GenerateFromVideo_throws_when_output_missing_despite_exit_zero()
        {
            var proc = new FakeProc { Exit = 0, CreateOutput = false }; // ffmpeg "succeeded" but wrote nothing
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ThumbnailGenerator(proc).GenerateFromVideoAsync("src.mp4", Out, 100, CancellationToken.None));
        }

        [Fact]
        public async Task NormalizeImage_scales_and_succeeds()
        {
            var proc = new FakeProc { CreateOutput = true };
            await new ThumbnailGenerator(proc).NormalizeImageAsync("upload.png", Out, CancellationToken.None);
            Assert.Contains("-i \"upload.png\"", proc.LastArgs);
            Assert.Contains("scale='min(640,iw)':-2", proc.LastArgs);
        }

        [Fact]
        public async Task NormalizeImage_throws_on_nonzero_exit()
        {
            var proc = new FakeProc { Exit = 2, CreateOutput = true };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ThumbnailGenerator(proc).NormalizeImageAsync("upload.png", Out, CancellationToken.None));
        }

        // Both poster paths run plain "ffmpeg", so the ONLY thing that keeps them off the 120-minute encode
        // ceiling is the key they hand the runner. Asserting it here means dropping the argument at either
        // call site fails a test instead of silently restoring the two-hour hang.
        [Fact]
        public async Task GenerateFromVideo_asks_for_the_thumbnail_ceiling()
        {
            var proc = new FakeProc { CreateOutput = true };
            await new ThumbnailGenerator(proc).GenerateFromVideoAsync("src.mp4", Out, 100, CancellationToken.None);
            Assert.Equal(TranscodeTimeoutOptions.ThumbnailTimeoutKey, proc.LastTimeoutKey);
        }

        [Fact]
        public async Task NormalizeImage_asks_for_the_thumbnail_ceiling()
        {
            var proc = new FakeProc { CreateOutput = true };
            await new ThumbnailGenerator(proc).NormalizeImageAsync("upload.png", Out, CancellationToken.None);
            Assert.Equal(TranscodeTimeoutOptions.ThumbnailTimeoutKey, proc.LastTimeoutKey);
        }

        private sealed class FakeProc : IProcessRunner
        {
            public int Exit { get; set; }
            public string Stderr { get; set; } = "";
            public bool CreateOutput { get; set; }
            public string? LastFile, LastArgs, LastTimeoutKey;

            public Task<(int ExitCode, string Stderr)> RunAsync(string fileName, string arguments, CancellationToken ct, Func<string, Task>? onStderrLine = null, string? timeoutKey = null)
            {
                LastFile = fileName; LastArgs = arguments; LastTimeoutKey = timeoutKey;
                if (CreateOutput)
                {
                    // the output path is the final quoted token of the ffmpeg args
                    var last = arguments.LastIndexOf('"');
                    var first = arguments.LastIndexOf('"', last - 1);
                    File.WriteAllText(arguments.Substring(first + 1, last - first - 1), "jpeg");
                }
                return Task.FromResult((Exit, Stderr));
            }

            // The thumbnail path never probes; present only to satisfy the interface.
            public Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(string fileName, string arguments, CancellationToken ct)
                => throw new NotSupportedException();
        }
    }
}
