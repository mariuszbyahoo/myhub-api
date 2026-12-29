using MyHub.VideoHosting.DAL.Repositories;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.API.BackgroundJobs
{
    /// <summary>
    /// On startup, finds transcode jobs left mid-flight by a crash/restart (Processing/Uploading),
    /// resets them to Queued, and re-enqueues them — making the pipeline recoverable.
    /// </summary>
    public class ProcessingRecoveryService : IHostedService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ProcessingRecoveryService> _logger;

        public ProcessingRecoveryService(IServiceScopeFactory scopeFactory, ILogger<ProcessingRecoveryService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var repo = scope.ServiceProvider.GetRequiredService<IProcessingRepository>();
                var interrupted = await repo.GetInterruptedAsync();
                foreach (var job in interrupted)
                {
                    _logger.LogWarning("Recovering interrupted transcode job {JobId} (was {Status}) -> re-enqueue", job.Id, job.Status);
                    await repo.SetStatusAsync(job.Id, DAL.DAOs.ProcessingJobStatus.Queued);
                    // null PerformContext placeholder — Hangfire substitutes the real context at run time.
                    BackgroundJob.Enqueue<VideoProcessingJob>(j => j.ExecuteAsync(job.Id, CancellationToken.None, null));
                }
                if (interrupted.Count > 0)
                    _logger.LogInformation("Re-enqueued {Count} interrupted transcode job(s).", interrupted.Count);
            }
            catch (Exception ex)
            {
                // Never block app startup on recovery.
                _logger.LogError(ex, "Transcode job recovery failed at startup.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
