using System;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Services.Processing
{
    /// <summary>
    /// Decides what happens when a transcode attempt fails, so the policy is testable in isolation from
    /// the Hangfire job. A transient failure (e.g. a mux hiccup after the encode finished) with the source
    /// still present in storage is retried WITHOUT deleting the source; a terminal failure (retries
    /// exhausted, or the source genuinely gone) marks the job Failed and deletes the orphaned source/poster.
    /// Cleanup therefore only ever runs on the terminal attempt — a pending retry can never race the delete
    /// that removes the very source it needs to re-run.
    /// </summary>
    public interface ITranscodeFailureHandler
    {
        /// <summary>
        /// Returns true if the caller should RETHROW so Hangfire re-enqueues (transient + attempt remains);
        /// false if the failure was terminal and has been finalised here (Failed status + orphan cleanup).
        /// </summary>
        Task<bool> HandleAsync(ProcessingJob job, Guid jobId, bool attemptsLeft,
            IVideoStorageProvider provider, string errorMessage, CancellationToken ct);
    }

    public class TranscodeFailureHandler : ITranscodeFailureHandler
    {
        private readonly IProcessingRepository _repo;
        private readonly ILogger<TranscodeFailureHandler> _logger;

        public TranscodeFailureHandler(IProcessingRepository repo, ILogger<TranscodeFailureHandler> logger)
        {
            _repo = repo;
            _logger = logger;
        }

        public async Task<bool> HandleAsync(ProcessingJob job, Guid jobId, bool attemptsLeft,
            IVideoStorageProvider provider, string errorMessage, CancellationToken ct)
        {
            if (attemptsLeft && await SourceStillExistsAsync(provider, job.SourceStoragePath, jobId, ct))
            {
                _logger.LogWarning("Job {JobId}: transcode failed but the source is intact and a retry " +
                    "remains — re-enqueueing (source NOT deleted). Cause: {Error}", jobId, errorMessage);
                return true; // retry
            }

            // Terminal: retries exhausted, or the source is gone (unrecoverable). Mark Failed and clean up.
            await _repo.SetStatusAsync(jobId, ProcessingJobStatus.Failed, errorMessage);
            await TryDeleteAsync(provider, job.SourceStoragePath, jobId, ct);   // orphaned source
            await TryDeleteAsync(provider, job.ThumbnailFileName, jobId, ct);   // orphaned poster (if any)
            return false;
        }

        // A definitive "gone" (404) returns false; any ambiguous storage error is treated as "still there"
        // so a transient blip biases toward retrying rather than discarding a good source. (Existence only
        // gates the retry branch; the terminal branch deletes regardless.)
        private async Task<bool> SourceStillExistsAsync(IVideoStorageProvider provider, string sourceStoragePath, Guid jobId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(sourceStoragePath)) return false;
            try { return await provider.ExistsAsync(sourceStoragePath, ct); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job {JobId}: source existence check failed; assuming present (favouring retry)", jobId);
                return true;
            }
        }

        // Best-effort deletion of an orphaned object (never rethrows — cleanup failure must not mask the job failure).
        private async Task TryDeleteAsync(IVideoStorageProvider provider, string sourceStoragePath, Guid jobId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(sourceStoragePath)) return;
            try
            {
                await provider.DeleteAsync(sourceStoragePath, ct);
                _logger.LogInformation("Job {JobId}: deleted orphaned object {Path}", jobId, sourceStoragePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job {JobId}: failed to delete orphaned object {Path}", jobId, sourceStoragePath);
            }
        }
    }
}
