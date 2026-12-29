using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class ProcessingRepository : IProcessingRepository
    {
        private readonly AppDbContext _context;

        public ProcessingRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<ProcessingJob> CreateAsync(ProcessingJob job)
        {
            if (job.Id == Guid.Empty) job.Id = Guid.NewGuid();
            job.CreatedAt = DateTimeOffset.UtcNow;
            _context.ProcessingJobs.Add(job);
            await _context.SaveChangesAsync();
            return job;
        }

        public async Task<ProcessingJob?> GetAsync(Guid id)
            => await _context.ProcessingJobs.FirstOrDefaultAsync(j => j.Id == id);

        public async Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null)
        {
            var job = await _context.ProcessingJobs.FirstOrDefaultAsync(j => j.Id == id);
            if (job == null) return;
            job.Status = status;
            if (status == ProcessingJobStatus.Processing && job.StartedAt == null)
                job.StartedAt = DateTimeOffset.UtcNow;
            if (status == ProcessingJobStatus.Failed)
                job.ErrorMessage = errorMessage;
            await _context.SaveChangesAsync();
        }

        public async Task SetProgressAsync(Guid id, int percent)
        {
            var job = await _context.ProcessingJobs.FirstOrDefaultAsync(j => j.Id == id);
            if (job == null) return;
            job.ProgressPercent = percent;
            await _context.SaveChangesAsync();
        }

        public async Task MarkCompletedAsync(Guid id, Guid videoMetadataId)
        {
            var job = await _context.ProcessingJobs.FirstOrDefaultAsync(j => j.Id == id);
            if (job == null) return;
            job.Status = ProcessingJobStatus.Completed;
            job.VideoMetadataId = videoMetadataId;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.ProgressPercent = 100;
            await _context.SaveChangesAsync();
        }

        public async Task<List<ProcessingJob>> GetInterruptedAsync()
            => await _context.ProcessingJobs
                .Where(j => j.Status == ProcessingJobStatus.Processing || j.Status == ProcessingJobStatus.Uploading)
                .ToListAsync();

        public async Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default)
            => await _context.ProcessingJobs
                .Where(j => j.Status != ProcessingJobStatus.Failed && j.SizeBytes != null)
                .SumAsync(j => j.SizeBytes!.Value, ct);
    }
}
