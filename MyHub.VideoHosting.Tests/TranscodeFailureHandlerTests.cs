using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The transcode retry guard: a transient failure with the source still present must be retried
    /// WITHOUT deleting the source (so the retry can re-run), while a terminal failure (retries exhausted
    /// OR source gone) marks the job Failed and deletes the orphan. Cleanup must never run on an attempt
    /// that will be retried — otherwise the retry races the delete and loses a good video.
    /// </summary>
    public class TranscodeFailureHandlerTests
    {
        private static ITranscodeFailureHandler NewHandler(FakeProcessingRepository repo) =>
            new TranscodeFailureHandler(repo, NullLogger<TranscodeFailureHandler>.Instance);

        private static ProcessingJob Sample() => new ProcessingJob
        {
            Id = Guid.NewGuid(),
            SourceStoragePath = "sources/abc/source.mp4",
            ThumbnailFileName = "sources/abc/thumb.png",
        };

        [Fact]
        public async Task Transient_failure_with_source_present_retries_and_does_not_delete()
        {
            var repo = new FakeProcessingRepository();
            var storage = new FakeStorageProvider { Exists = true };
            var job = Sample();

            var shouldRetry = await NewHandler(repo).HandleAsync(
                job, job.Id, attemptsLeft: true, storage, "mux failed", CancellationToken.None);

            Assert.True(shouldRetry);            // caller rethrows -> Hangfire retries
            Assert.Empty(storage.Deleted);       // source NOT deleted (the retry needs it)
            Assert.Null(repo.LastStatus);        // not marked Failed yet
        }

        [Fact]
        public async Task Missing_source_is_terminal_marks_failed_and_deletes_orphans()
        {
            var repo = new FakeProcessingRepository();
            var storage = new FakeStorageProvider { Exists = false }; // genuinely gone
            var job = Sample();

            var shouldRetry = await NewHandler(repo).HandleAsync(
                job, job.Id, attemptsLeft: true, storage, "boom", CancellationToken.None);

            Assert.False(shouldRetry);           // do NOT retry a lost source
            Assert.Equal(ProcessingJobStatus.Failed, repo.LastStatus);
            Assert.Equal("boom", repo.LastError);
            Assert.Contains(job.SourceStoragePath, storage.Deleted);
            Assert.Contains(job.ThumbnailFileName, storage.Deleted);
        }

        [Fact]
        public async Task Exhausted_retries_are_terminal_even_when_source_still_present()
        {
            var repo = new FakeProcessingRepository();
            var storage = new FakeStorageProvider { Exists = true };
            var job = Sample();

            var shouldRetry = await NewHandler(repo).HandleAsync(
                job, job.Id, attemptsLeft: false, storage, "still failing", CancellationToken.None);

            Assert.False(shouldRetry);           // no attempts left -> terminal
            Assert.Equal(ProcessingJobStatus.Failed, repo.LastStatus);
            Assert.Contains(job.SourceStoragePath, storage.Deleted); // cleanup runs on the LAST attempt
        }

        [Fact]
        public async Task Ambiguous_existence_error_favours_retry()
        {
            var repo = new FakeProcessingRepository();
            var storage = new FakeStorageProvider { ThrowOnExists = true };
            var job = Sample();

            var shouldRetry = await NewHandler(repo).HandleAsync(
                job, job.Id, attemptsLeft: true, storage, "transient blip", CancellationToken.None);

            Assert.True(shouldRetry);            // unknown existence -> assume present, don't discard
            Assert.Empty(storage.Deleted);
        }

        private sealed class FakeStorageProvider : IVideoStorageProvider
        {
            public bool Exists { get; set; }
            public bool ThrowOnExists { get; set; }
            public List<string> Deleted { get; } = new();
            public VideoFormat Format => VideoFormat.TwoD;

            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default)
                => ThrowOnExists ? throw new InvalidOperationException("R2 unreachable") : Task.FromResult(Exists);

            public Task DeleteAsync(string storagePath, CancellationToken ct = default)
            {
                Deleted.Add(storagePath);
                return Task.CompletedTask;
            }

            public Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null) => throw new NotImplementedException();
            public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry) => throw new NotImplementedException();
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry) => throw new NotImplementedException();
        }

        private sealed class FakeProcessingRepository : IProcessingRepository
        {
            public ProcessingJobStatus? LastStatus { get; private set; }
            public string? LastError { get; private set; }

            public Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null)
            {
                LastStatus = status;
                LastError = errorMessage;
                return Task.CompletedTask;
            }

            public Task<ProcessingJob> CreateAsync(ProcessingJob job) => throw new NotImplementedException();
            public Task<ProcessingJob?> GetAsync(Guid id) => throw new NotImplementedException();
            public Task SetProgressAsync(Guid id, int percent) => throw new NotImplementedException();
            public Task MarkCompletedAsync(Guid id, Guid videoMetadataId) => throw new NotImplementedException();
            public Task<List<ProcessingJob>> GetInterruptedAsync() => throw new NotImplementedException();
            public Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        }
    }
}
