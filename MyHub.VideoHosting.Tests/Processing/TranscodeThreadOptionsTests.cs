using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Infrastructure.Video;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.Processing
{
    // ffmpeg runs in-process with the API, so an uncapped ladder encode can starve the request pipeline on
    // a small box. Guards the default (ProcessorCount - 1, floored at 1), the configuration precedence
    // (flat env var > nested appsettings key > default) and that the resolved value reaches the ffmpeg
    // command line for every thread pool it sizes.
    public class TranscodeThreadOptionsTests
    {
        [Theory]
        [InlineData(32, 31)]
        [InlineData(4, 3)]    // current prod box: effectively unaffected
        [InlineData(2, 1)]    // small VPS: one core left for the API
        [InlineData(1, 1)]    // floor: a 1-core box must still encode
        [InlineData(0, 1)]
        public void Default_IsOneCoreFewer_FlooredAtOne(int processorCount, int expected)
        {
            Assert.Equal(expected, TranscodeThreadOptions.DefaultFor(processorCount));
        }

        [Fact]
        public void Unset_ResolvesToProcessorCountMinusOne()
        {
            Assert.Equal(Math.Max(1, Environment.ProcessorCount - 1), new TranscodeThreadOptions().ResolvedFfmpegThreads);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-4)]
        public void NonPositive_FallsBackToDefault(int configured)
        {
            var opts = new TranscodeThreadOptions { FfmpegThreads = configured };
            Assert.Equal(TranscodeThreadOptions.DefaultFfmpegThreads, opts.ResolvedFfmpegThreads);
        }

        [Fact]
        public void Explicit_IsUsedAsIs()
        {
            Assert.Equal(5, new TranscodeThreadOptions { FfmpegThreads = 5 }.ResolvedFfmpegThreads);
        }

        private static IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
                .Build();

        [Fact]
        public void Config_FlatEnvVarWinsOverNestedKey()
        {
            var opts = Program.ReadTranscodeThreadOptions(Config(
                ("TRANSCODE_FFMPEG_THREADS", "2"), ("Transcode:FfmpegThreads", "6")));
            Assert.Equal(2, opts.ResolvedFfmpegThreads);
        }

        [Fact]
        public void Config_NestedKeyWinsOverDefault()
        {
            var opts = Program.ReadTranscodeThreadOptions(Config(("Transcode:FfmpegThreads", "6")));
            Assert.Equal(6, opts.ResolvedFfmpegThreads);
        }

        [Fact]
        public void Config_Unset_ResolvesToDefault()
        {
            var opts = Program.ReadTranscodeThreadOptions(Config());
            Assert.Equal(TranscodeThreadOptions.AutoFfmpegThreads, opts.FfmpegThreads);
            Assert.Equal(TranscodeThreadOptions.DefaultFfmpegThreads, opts.ResolvedFfmpegThreads);
        }

        [Fact]
        public void Config_ZeroFromDeployPassThrough_ResolvesToDefault()
        {
            // deploy/docker-compose.yml passes ${TRANSCODE_FFMPEG_THREADS:-0}, so "unset" arrives as "0".
            var opts = Program.ReadTranscodeThreadOptions(Config(("TRANSCODE_FFMPEG_THREADS", "0")));
            Assert.Equal(TranscodeThreadOptions.DefaultFfmpegThreads, opts.ResolvedFfmpegThreads);
        }

        [Fact]
        public void Args_CapDecoderFilterGraphAndEncoder()
        {
            var rungs = HlsLadderTranscoder.SelectRungs(VideoFormat.TwoD, 1080);
            var args = HlsLadderTranscoder.BuildHlsLadderArgs("/s.mp4", "/o", rungs, hasAudio: true, threads: 3);

            Assert.Contains("-filter_complex_threads 3", args);
            // Decoder: -threads is an input option only BEFORE -i.
            Assert.Matches(@"-threads 3 -i ""/s\.mp4""", args);
            // Encoder: after -c:v libx264, i.e. on the output side.
            Assert.Contains("-c:v libx264 -threads 3 ", args);
            Assert.Equal(2, Regex.Matches(args, @"(?<!_)-threads \d+").Count);
        }

        [Fact]
        public async Task TranscodeAsync_PassesResolvedThreadsToFfmpeg()
        {
            var proc = new CapturingProc();
            var transcoder = new HlsLadderTranscoder(proc, new TranscodeThreadOptions { FfmpegThreads = 2 });
            var outDir = Path.Combine(Path.GetTempPath(), "kan112-" + Guid.NewGuid().ToString("N"));
            try
            {
                await transcoder.TranscodeAsync("/src.mp4", outDir, CancellationToken.None);
            }
            finally
            {
                if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
            }

            Assert.Equal("ffmpeg", proc.LastFile);
            Assert.Contains("-filter_complex_threads 2 -threads 2 -i", proc.LastArgs);
            Assert.Contains("-c:v libx264 -threads 2 ", proc.LastArgs);
        }

        private sealed class CapturingProc : IProcessRunner
        {
            public string? LastFile, LastArgs;

            public Task<(int ExitCode, string Stderr)> RunAsync(string fileName, string arguments, CancellationToken ct, Func<string, Task>? onStderrLine = null, string? timeoutKey = null)
            {
                LastFile = fileName; LastArgs = arguments;
                return Task.FromResult((0, ""));
            }

            // Probes: a 1080p source with an audio stream.
            public Task<(int ExitCode, string Stdout, string Stderr)> RunCapturingStdoutAsync(string fileName, string arguments, CancellationToken ct)
                => Task.FromResult((0, arguments.Contains("stream=height") ? "1080" : "1", ""));
        }
    }
}
