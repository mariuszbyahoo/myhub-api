using MyHub.VideoHosting.DAL.DAOs;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    // Lives in DAL (not Contracts) because it operates on the ProcessingJob DAO; Contracts cannot
    // reference DAL. Consistent with the repository pattern here (Contracts interfaces use DTOs).
    public interface IProcessingRepository
    {
        Task<ProcessingJob> CreateAsync(ProcessingJob job);
        Task<ProcessingJob?> GetAsync(Guid id);
        Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null);
        Task SetProgressAsync(Guid id, int percent);
        Task MarkCompletedAsync(Guid id, Guid videoMetadataId);
        /// <summary>Jobs left mid-flight (Processing/Uploading) by a crash — for startup recovery.</summary>
        Task<List<ProcessingJob>> GetInterruptedAsync();

        /// <summary>
        /// Total declared source bytes this instance has accepted — the "used" side of the upload storage
        /// quota. Failed jobs are excluded (their source is discarded), as are legacy rows with no
        /// recorded size.
        /// </summary>
        Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default);
    }
}
