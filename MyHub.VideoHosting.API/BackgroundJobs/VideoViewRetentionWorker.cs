using MyHub.VideoHosting.Contracts.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.BackgroundJobs
{
    /// <summary>
    /// KAN-159 retention: periodically deletes VideoView rows older than 30 days (VideoMetadata.ViewCount keeps
    /// the total). Same shape as TokenCleanupWorker: a failing iteration is logged and retried with exponential
    /// backoff instead of escaping ExecuteAsync, which would stop the host. The delete is idempotent, so several
    /// instances running it concurrently is harmless.
    /// </summary>
    public class VideoViewRetentionWorker : BackgroundService
    {
        private static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromHours(6);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<VideoViewRetentionWorker> _logger;
        private readonly TimeSpan _interval;
        private readonly TimeSpan _maxBackoff;

        public VideoViewRetentionWorker(IServiceScopeFactory scopeFactory, ILogger<VideoViewRetentionWorker> logger)
            : this(scopeFactory, logger, DefaultInterval, DefaultMaxBackoff)
        {
        }

        /// <summary>Overload with explicit timings (tests). DI uses the two-argument constructor.</summary>
        public VideoViewRetentionWorker(IServiceScopeFactory scopeFactory, ILogger<VideoViewRetentionWorker> logger,
            TimeSpan interval, TimeSpan maxBackoff)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _interval = interval;
            _maxBackoff = maxBackoff < interval ? interval : maxBackoff;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var consecutiveFailures = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using (var scope = _scopeFactory.CreateScope())
                    {
                        var views = scope.ServiceProvider.GetRequiredService<IVideoViewService>();
                        var deleted = await views.PurgeExpiredViewsAsync(stoppingToken);
                        if (deleted > 0)
                            _logger.LogInformation("Purged {Count} video view row(s) past the retention window", deleted);
                    }
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    _logger.LogError(ex, "Video view retention purge failed (attempt {Failures}); retrying in {Delay}",
                        consecutiveFailures, NextDelay(consecutiveFailures));
                }

                try
                {
                    await Task.Delay(NextDelay(consecutiveFailures), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // interval while healthy; interval * 2^failures after errors, capped at _maxBackoff.
        private TimeSpan NextDelay(int consecutiveFailures)
        {
            if (consecutiveFailures <= 0) return _interval;
            var factor = Math.Pow(2, Math.Min(consecutiveFailures, 30));
            var ticks = Math.Min(_interval.Ticks * factor, _maxBackoff.Ticks);
            return TimeSpan.FromTicks((long)ticks);
        }
    }
}
