using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Processing
{
    // Drives the full VideoProcessingJob.ExecuteAsync orchestration with fakes + a real temp filesystem +
    // an EF-InMemory AppDbContext (the transcoder/thumbnailer/storage are faked so no ffmpeg runs).
    // Asserts the status transitions, the HLS+thumbnail uploads under videos/{jobId}/ & thumbnails/, the
    // persisted VideoMetadata (JobId, master path, qualities, thumbnail, IsPublic), completion, source
    // retention, the poster-vs-frame branch, thumbnail-failure tolerance, not-found, and the retry decision.
    public class VideoProcessingJobTests : IDisposable
    {
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "vpj-tests-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(_tempRoot, true); } catch { } }

        private static ProcessingJob Job(Guid id, string videoType = "Premium", string? thumbnailFileName = null) => new()
        {
            Id = id,
            SourceFileName = "clip.mp4",
            SourceStoragePath = $"sources/{id}/source.mp4",
            Title = "My Clip",
            Description = "Desc",
            Length = "00:01:40",
            VideoType = videoType,
            VideoFormat = VideoFormat.TwoD,
            UploaderId = "uploader-1",
            ThumbnailFileName = thumbnailFileName,
        };

        private (VideoProcessingJob job, FakeRepo repo, FakeStorage storage, ServiceProvider sp, FakeFailure failure)
            Build(ProcessingJob? seededJob, bool retainSource = true, FakeTranscoder? transcoder = null, FakeThumbs? thumbs = null,
                FailingCompletionInterceptor? interceptor = null)
        {
            var repo = new FakeRepo { JobToReturn = seededJob };
            var storage = new FakeStorage();
            var resolver = new FakeResolver(storage);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ProcessingTempDir"] = _tempRoot,
                ["Storage:RetainSourceAfterTranscode"] = retainSource ? "true" : "false",
            }).Build();

            var dbName = "vpj-" + Guid.NewGuid(); // one shared in-memory store for this Build()'s provider
            var sp = new ServiceCollection()
                .AddDbContext<AppDbContext>(o =>
                {
                    o.UseInMemoryDatabase(dbName);
                    if (interceptor != null) o.AddInterceptors(interceptor);
                })
                .BuildServiceProvider();

            // The completion (Status=Completed + VideoMetadataId) is written to the ProcessingJobs row in the
            // same SaveChanges as the metadata (KAN-188), so the job must exist in the DB, not only in the fake repo.
            if (seededJob != null)
            {
                using var seedScope = sp.CreateScope();
                var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                seedDb.ProcessingJobs.Add(Job(seededJob.Id, seededJob.VideoType ?? "Premium", seededJob.ThumbnailFileName));
                seedDb.SaveChanges();
            }

            var failure = new FakeFailure();
            var job = new VideoProcessingJob(transcoder ?? new FakeTranscoder(), repo, resolver,
                thumbs ?? new FakeThumbs(), sp.GetRequiredService<IServiceScopeFactory>(), config, failure,
                NullLogger<VideoProcessingJob>.Instance);
            return (job, repo, storage, sp, failure);
        }

        private static VideoMetadata? PersistedMeta(ServiceProvider sp)
        {
            using var scope = sp.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AppDbContext>().VideosMetadata.FirstOrDefault();
        }

        private static List<VideoMetadata> AllMeta(ServiceProvider sp)
        {
            using var scope = sp.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AppDbContext>().VideosMetadata.ToList();
        }

        private static ProcessingJob PersistedJob(ServiceProvider sp, Guid jobId)
        {
            using var scope = sp.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AppDbContext>().ProcessingJobs.AsNoTracking().Single(j => j.Id == jobId);
        }

        // The metadata id the (single) persisted job was completed with, or null if no job is Completed.
        private static Guid? CompletedMetadataId(ServiceProvider sp)
        {
            using var scope = sp.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AppDbContext>().ProcessingJobs
                .Where(j => j.Status == ProcessingJobStatus.Completed).Select(j => j.VideoMetadataId).SingleOrDefault();
        }

        // KAN-188: the metadata insert and the job completion are ONE SaveChanges. If that save fails, neither
        // lands (no orphan metadata row), the job stays un-completed, and the Hangfire retry then produces
        // exactly one metadata row and a Completed job.
        [Fact]
        public async Task Failure_on_the_completing_save_leaves_no_orphan_and_the_retry_yields_one_row_and_a_completed_job()
        {
            var jobId = Guid.NewGuid();
            var interceptor = new FailingCompletionInterceptor { FailuresLeft = 1 };
            var (job, _, _, sp, failure) = Build(Job(jobId), interceptor: interceptor);

            await job.ExecuteAsync(jobId, CancellationToken.None); // first attempt: completing save throws
            Assert.True(failure.Called);
            Assert.Empty(AllMeta(sp));                                              // no orphan row
            Assert.NotEqual(ProcessingJobStatus.Completed, PersistedJob(sp, jobId).Status);

            await job.ExecuteAsync(jobId, CancellationToken.None); // retry

            var rows = AllMeta(sp);
            var meta = Assert.Single(rows);
            Assert.Equal(jobId, meta.JobId);
            var completed = PersistedJob(sp, jobId);
            Assert.Equal(ProcessingJobStatus.Completed, completed.Status);
            Assert.Equal(meta.Id, completed.VideoMetadataId);
            Assert.Equal(100, completed.ProgressPercent);
        }

        // KAN-188: a metadata row already written for this job by an earlier, partially-failed attempt (the
        // pre-fix two-scope write) is reused on retry — updated in place, not duplicated — and the poster is
        // re-uploaded under the SAME metadata id.
        [Fact]
        public async Task Retry_over_an_orphan_metadata_row_reuses_it_instead_of_inserting_a_duplicate()
        {
            var jobId = Guid.NewGuid();
            var (job, _, storage, sp, _) = Build(Job(jobId, videoType: "Free"));
            var orphanId = Guid.NewGuid();
            var orphanCreated = DateTimeOffset.UtcNow.AddMinutes(-5);
            using (var scope = sp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = orphanId, JobId = jobId, Name = "stale", Description = "stale", Length = "00:00:01",
                    ThumbnailName = string.Empty, BlobUrl = "stale", CreatedOn = orphanCreated,
                });
                db.SaveChanges();
            }

            await job.ExecuteAsync(jobId, CancellationToken.None);

            var meta = Assert.Single(AllMeta(sp));
            Assert.Equal(orphanId, meta.Id);
            Assert.Equal("My Clip", meta.Name);                                   // refreshed from the job
            Assert.Equal($"videos/{jobId}/master.m3u8", meta.HlsMasterPlaylistPath);
            Assert.True(meta.IsPublic);
            Assert.Equal(orphanCreated, meta.CreatedOn);                          // original creation time kept
            Assert.Equal($"{orphanId}.jpg", meta.ThumbnailName);
            Assert.Contains($"thumbnails/{orphanId}.jpg", storage.Uploaded);
            Assert.Equal(orphanId, CompletedMetadataId(sp));
        }

        [Fact]
        public async Task Happy_path_transcodes_uploads_persists_and_completes()
        {
            var jobId = Guid.NewGuid();
            var (job, repo, storage, sp, _) = Build(Job(jobId, videoType: "Free"));

            await job.ExecuteAsync(jobId, CancellationToken.None);

            // status transitions
            Assert.Contains(ProcessingJobStatus.Processing, repo.Statuses);
            Assert.Contains(ProcessingJobStatus.Uploading, repo.Statuses);

            // HLS tree + thumbnail uploaded under the job's namespace
            Assert.Contains(storage.Uploaded, k => k == $"videos/{jobId}/master.m3u8");
            Assert.Contains(storage.Uploaded, k => k.StartsWith($"videos/{jobId}/v0/"));
            Assert.Contains(storage.Uploaded, k => k.StartsWith("thumbnails/") && k.EndsWith(".jpg"));

            // metadata persisted + completion
            var meta = PersistedMeta(sp)!;
            Assert.Equal(jobId, meta.JobId);
            Assert.Equal($"videos/{jobId}/master.m3u8", meta.HlsMasterPlaylistPath);
            Assert.Contains($"videos/{jobId}/v0/index.m3u8", meta.AvailableQualities);
            Assert.False(string.IsNullOrEmpty(meta.ThumbnailName));
            Assert.True(meta.IsPublic); // VideoType "Free"
            Assert.Equal(100, meta.DurationSeconds); // KAN-157: the transcoder's ffprobe'd duration is persisted
            Assert.Equal("00:01:40", meta.Length);   // the free-text Length is kept as-is
            Assert.Equal(meta.Id, CompletedMetadataId(sp));
            Assert.Equal($"{meta.Id}", Path.GetFileNameWithoutExtension(meta.ThumbnailName));

            // temp dir cleaned up
            Assert.False(Directory.Exists(Path.Combine(_tempRoot, jobId.ToString())));
        }

        // KAN-157: a retry whose duration probe came back empty must not wipe a value already stored.
        [Fact]
        public async Task An_empty_duration_probe_keeps_an_existing_value()
        {
            var jobId = Guid.NewGuid();
            var (job, _, _, sp, _) = Build(Job(jobId), transcoder: new FakeTranscoder { DurationSeconds = null });
            using (var scope = sp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = Guid.NewGuid(), JobId = jobId, Name = "stale", Description = "stale", Length = "",
                    ThumbnailName = string.Empty, BlobUrl = "stale", CreatedOn = DateTimeOffset.UtcNow, DurationSeconds = 77,
                });
                db.SaveChanges();
            }

            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.Equal(77, Assert.Single(AllMeta(sp)).DurationSeconds);
        }

        [Fact]
        public async Task Premium_video_is_not_public()
        {
            var jobId = Guid.NewGuid();
            var (job, _, _, sp, _) = Build(Job(jobId, videoType: "Premium"));
            await job.ExecuteAsync(jobId, CancellationToken.None);
            Assert.False(PersistedMeta(sp)!.IsPublic);
        }

        [Theory]
        [InlineData("05:30")]   // mm:ss
        [InlineData("garbage")] // unparseable -> 0 (duration-unknown path)
        [InlineData("")]        // empty -> 0
        public async Task Completes_regardless_of_the_length_format(string length)
        {
            var jobId = Guid.NewGuid();
            var jobDao = Job(jobId);
            jobDao.Length = length;
            var (job, repo, _, sp, _) = Build(jobDao);

            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.Equal(PersistedMeta(sp)!.Id, CompletedMetadataId(sp));
        }

        // Same rows as DeoVRServiceTests: the job and the DeoVR descriptor read a length the same way. The job passes
        // no duration hint (null) when the length gives none (0).
        [Theory]
        [MemberData(nameof(VideoLengthRows.ColonLengths), MemberType = typeof(VideoLengthRows))]
        public async Task Passes_two_parts_as_minutes_and_seconds_and_three_parts_as_hours_minutes_and_seconds_to_the_transcoder(string length, int expected)
        {
            var jobId = Guid.NewGuid();
            var jobDao = Job(jobId);
            jobDao.Length = length;
            var transcoder = new FakeTranscoder();
            var (job, _, _, _, _) = Build(jobDao, transcoder: transcoder);

            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.Equal(expected > 0 ? expected : (int?)null, transcoder.ReceivedDurationSeconds);
        }

        [Fact]
        public async Task Missing_job_is_a_no_op()
        {
            var (job, repo, storage, sp, _) = Build(seededJob: null);
            await job.ExecuteAsync(Guid.NewGuid(), CancellationToken.None);

            Assert.Empty(repo.Statuses);
            Assert.Empty(storage.Uploaded);
            Assert.Null(PersistedMeta(sp));
        }

        [Fact]
        public async Task Uploaded_poster_is_normalized_not_frame_extracted()
        {
            var jobId = Guid.NewGuid();
            var thumbs = new FakeThumbs();
            var (job, _, storage, _, _) = Build(Job(jobId, thumbnailFileName: $"thumbs/{jobId}/poster.png"), thumbs: thumbs);

            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.True(thumbs.NormalizeCalled);
            Assert.False(thumbs.GenerateCalled);
            // the uploaded poster source was downloaded
            Assert.Contains(storage.Downloaded, p => p == $"thumbs/{jobId}/poster.png");
        }

        [Fact]
        public async Task No_poster_extracts_a_frame_from_the_source()
        {
            var jobId = Guid.NewGuid();
            var thumbs = new FakeThumbs();
            var (job, _, _, _, _) = Build(Job(jobId, thumbnailFileName: null), thumbs: thumbs);

            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.True(thumbs.GenerateCalled);
            Assert.False(thumbs.NormalizeCalled);
        }

        [Fact]
        public async Task Thumbnail_failure_still_publishes_the_video_without_a_poster()
        {
            var jobId = Guid.NewGuid();
            var (job, repo, _, sp, _) = Build(Job(jobId), thumbs: new FakeThumbs { Throw = true });

            await job.ExecuteAsync(jobId, CancellationToken.None);

            var meta = PersistedMeta(sp)!;
            Assert.Equal(string.Empty, meta.ThumbnailName); // no poster, but still published
            Assert.Equal(meta.Id, CompletedMetadataId(sp));
        }

        // A poster ffmpeg that hits its own (short) ceiling must stay a cosmetic loss. The ladder is already
        // transcoded and uploaded by that point, so failing the job over it would throw away finished work —
        // and, unlike an encode timeout, the same ProcessTimeoutException reaching the outer handler WOULD
        // mark the job Failed. This pins the distinction.
        [Fact]
        public async Task Thumbnail_timeout_still_publishes_the_video_without_a_poster()
        {
            var jobId = Guid.NewGuid();
            var (job, repo, storage, sp, failure) = Build(Job(jobId), thumbs: new FakeThumbs { ThrowTimeout = true });

            await job.ExecuteAsync(jobId, CancellationToken.None);

            var meta = PersistedMeta(sp)!;
            Assert.Equal(string.Empty, meta.ThumbnailName);          // posterless -> client falls back to the gradient
            Assert.Equal(meta.Id, CompletedMetadataId(sp));         // ...but the video is published
            Assert.False(failure.Called);                            // and NOT routed through the terminal-failure path
            Assert.Contains(storage.Uploaded, k => k == $"videos/{jobId}/master.m3u8"); // the transcode is kept
        }

        [Fact]
        public async Task Source_is_retained_by_default()
        {
            var jobId = Guid.NewGuid();
            var (job, _, storage, _, _) = Build(Job(jobId), retainSource: true);
            await job.ExecuteAsync(jobId, CancellationToken.None);
            Assert.DoesNotContain(storage.Deleted, p => p.Contains("source"));
        }

        [Fact]
        public async Task Source_is_deleted_when_retention_disabled()
        {
            var jobId = Guid.NewGuid();
            var (job, _, storage, _, _) = Build(Job(jobId, thumbnailFileName: $"thumbs/{jobId}/p.png"), retainSource: false);
            await job.ExecuteAsync(jobId, CancellationToken.None);

            Assert.Contains($"sources/{jobId}/source.mp4", storage.Deleted);
            Assert.Contains($"thumbs/{jobId}/p.png", storage.Deleted);
        }

        [Fact]
        public async Task Transcode_failure_routes_through_the_handler_and_rethrows_when_a_retry_remains()
        {
            var jobId = Guid.NewGuid();
            var (job, _, _, _, failure) = Build(Job(jobId), transcoder: new FakeTranscoder { Throw = true });
            failure.ShouldRetry = true;

            await Assert.ThrowsAnyAsync<Exception>(() => job.ExecuteAsync(jobId, CancellationToken.None));
            Assert.True(failure.Called);
            Assert.True(failure.AttemptsLeftSeen); // null PerformContext => first attempt => a retry remains
        }

        [Fact]
        public async Task Transcode_failure_that_is_terminal_does_not_rethrow()
        {
            var jobId = Guid.NewGuid();
            var (job, _, _, _, failure) = Build(Job(jobId), transcoder: new FakeTranscoder { Throw = true });
            failure.ShouldRetry = false;

            await job.ExecuteAsync(jobId, CancellationToken.None); // must not throw
            Assert.True(failure.Called);
        }

        // KAN-143: a deterministic encoder failure is terminal on the FIRST attempt (attemptsLeft: false) and
        // is not rethrown, so Hangfire's AutomaticRetry never re-runs a transcode that would fail identically.
        [Fact]
        public async Task Non_retryable_transcode_failure_is_terminal_on_the_first_attempt_and_not_rethrown()
        {
            var jobId = Guid.NewGuid();
            var (job, _, _, _, failure) = Build(Job(jobId), transcoder: new FakeTranscoder { ThrowNonRetryable = true });
            failure.ShouldRetry = true; // would retry if the job asked; it must not ask

            await job.ExecuteAsync(jobId, CancellationToken.None); // must not throw
            Assert.True(failure.Called);
            Assert.False(failure.AttemptsLeftSeen);
            Assert.Contains("pix_fmt=yuv422p10le", failure.ErrorMessageSeen);
        }

        // ================= fakes =================

        private sealed class FakeRepo : IProcessingRepository
        {
            public ProcessingJob? JobToReturn;
            public readonly List<ProcessingJobStatus> Statuses = new();
            public Guid? CompletedMetadataId;

            public Task<ProcessingJob?> GetAsync(Guid id) => Task.FromResult(JobToReturn);
            public Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null) { Statuses.Add(status); return Task.CompletedTask; }
            public Task SetProgressAsync(Guid id, int percent) => Task.CompletedTask;
            public Task MarkCompletedAsync(Guid id, Guid videoMetadataId) { CompletedMetadataId = videoMetadataId; return Task.CompletedTask; }
            public Task<ProcessingJob> CreateAsync(ProcessingJob job) => throw new NotImplementedException();
            public Task<List<ProcessingJob>> GetInterruptedAsync() => throw new NotImplementedException();
            public Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        }

        // Throws from the SaveChanges that completes a ProcessingJob (the atomic metadata+completion write),
        // FailuresLeft times — simulating a DB failure at the exact point the pre-fix code split in two.
        private sealed class FailingCompletionInterceptor : SaveChangesInterceptor
        {
            public int FailuresLeft;
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
                InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var completing = eventData.Context!.ChangeTracker.Entries<ProcessingJob>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Status == ProcessingJobStatus.Completed);
                if (completing && FailuresLeft > 0)
                {
                    FailuresLeft--;
                    throw new InvalidOperationException("simulated DB failure on the completing save");
                }
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        private sealed class FakeResolver : IVideoStorageProviderResolver
        {
            private readonly IVideoStorageProvider _p;
            public FakeResolver(IVideoStorageProvider p) => _p = p;
            public IVideoStorageProvider Resolve(VideoFormat format) => _p;
        }

        private sealed class FakeStorage : IVideoStorageProvider
        {
            public readonly List<string> Uploaded = new();
            public readonly List<string> Downloaded = new();
            public readonly List<string> Deleted = new();

            public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default)
            {
                Downloaded.Add(storagePath);
                return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("fake-bytes")));
            }
            public Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null)
            { Uploaded.Add(storagePath); return Task.CompletedTask; }
            public Task DeleteAsync(string storagePath, CancellationToken ct = default) { Deleted.Add(storagePath); return Task.CompletedTask; }
            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default) => Task.FromResult(true);
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default) => Task.CompletedTask;
            public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry) => throw new NotImplementedException();
            public VideoFormat Format => VideoFormat.TwoD;
            public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry) => throw new NotImplementedException();
        }

        private sealed class FakeTranscoder : IHlsLadderTranscoder
        {
            public bool Throw { get; set; }
            public bool ThrowNonRetryable { get; set; }
            public int? DurationSeconds { get; set; } = 100;
            public int? ReceivedDurationSeconds { get; private set; }
            public Task<HlsLadderResult> TranscodeAsync(string sourcePath, string outputDir, CancellationToken ct,
                Func<int, Task>? onProgress = null, int? durationSeconds = null, VideoFormat format = VideoFormat.TwoD)
            {
                ReceivedDurationSeconds = durationSeconds;
                if (Throw) throw new InvalidOperationException("ffmpeg exploded");
                if (ThrowNonRetryable) throw new NonRetryableTranscodeException("ffmpeg exited 234: cannot transcode this source (codec=hevc, pix_fmt=yuv422p10le, size=320x240, bit_depth=10); not retried.");
                // Write a minimal HLS tree so the job's upload-enumeration has real files.
                Directory.CreateDirectory(Path.Combine(outputDir, "v0"));
                File.WriteAllText(Path.Combine(outputDir, "master.m3u8"), "#EXTM3U");
                File.WriteAllText(Path.Combine(outputDir, "v0", "index.m3u8"), "#EXTM3U");
                File.WriteAllText(Path.Combine(outputDir, "v0", "seg_000.ts"), "ts");
                return Task.FromResult(new HlsLadderResult
                {
                    MasterPlaylistRelativePath = "master.m3u8",
                    Qualities = new Dictionary<string, string> { ["1080p"] = "v0/index.m3u8" },
                    Heights = new List<int> { 1080 },
                    DurationSeconds = DurationSeconds,
                });
            }
        }

        private sealed class FakeThumbs : IThumbnailGenerator
        {
            public bool Throw { get; set; }
            public bool ThrowTimeout { get; set; }
            public bool GenerateCalled, NormalizeCalled;
            public Task GenerateFromVideoAsync(string sourcePath, string outputJpgPath, int? durationSeconds, CancellationToken ct)
            { GenerateCalled = true; return Write(outputJpgPath); }
            public Task NormalizeImageAsync(string inputImagePath, string outputJpgPath, CancellationToken ct)
            { NormalizeCalled = true; return Write(outputJpgPath); }
            private Task Write(string outputJpgPath)
            {
                if (ThrowTimeout) throw new ProcessTimeoutException("ffmpeg", TimeSpan.FromSeconds(300));
                if (Throw) throw new InvalidOperationException("thumbnail ffmpeg failed");
                File.WriteAllText(outputJpgPath, "jpeg");
                return Task.CompletedTask;
            }
        }

        private sealed class FakeFailure : ITranscodeFailureHandler
        {
            public bool ShouldRetry { get; set; }
            public bool Called, AttemptsLeftSeen;
            public string ErrorMessageSeen = "";
            public Task<bool> HandleAsync(ProcessingJob job, Guid jobId, bool attemptsLeft, IVideoStorageProvider provider, string errorMessage, CancellationToken ct)
            { Called = true; AttemptsLeftSeen = attemptsLeft; ErrorMessageSeen = errorMessage; return Task.FromResult(ShouldRetry); }
        }
    }
}
