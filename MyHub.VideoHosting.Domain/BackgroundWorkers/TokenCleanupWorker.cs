using MyHub.VideoHosting.Contracts.Services.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Domain.BackgroundWorkers
{

    namespace MyHub.VideoHosting.Domain.Services
    {
        /// <summary>
        /// Periodically deletes expired authorization codes. A failing iteration (e.g. a transient DB error)
        /// is logged and retried with exponential backoff instead of escaping ExecuteAsync — under the default
        /// BackgroundServiceExceptionBehavior.StopHost an unhandled exception here would stop the whole API.
        /// </summary>
        public class TokenCleanupWorker : BackgroundService
        {
            private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);
            private static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromMinutes(5);

            private readonly IServiceScopeFactory _serviceScopeFactory;
            private readonly ILogger<TokenCleanupWorker> _logger;
            private readonly TimeSpan _interval;
            private readonly TimeSpan _maxBackoff;

            public TokenCleanupWorker(IServiceScopeFactory serviceScopeFactory, ILogger<TokenCleanupWorker> logger)
                : this(serviceScopeFactory, logger, DefaultInterval, DefaultMaxBackoff)
            {
            }

            /// <summary>Overload with explicit timings (tests). DI uses the two-argument constructor.</summary>
            public TokenCleanupWorker(IServiceScopeFactory serviceScopeFactory, ILogger<TokenCleanupWorker> logger,
                TimeSpan interval, TimeSpan maxBackoff)
            {
                _serviceScopeFactory = serviceScopeFactory;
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
                        using (var scope = _serviceScopeFactory.CreateScope())
                        {
                            var authCodeRepository = scope.ServiceProvider.GetRequiredService<IAuthorizationCodeService>();
                            await authCodeRepository.ClearExpiredAuthorizationCodes();
                        }
                        if (consecutiveFailures > 0)
                            _logger.LogInformation("Expired authorization code cleanup recovered after {Failures} failed attempt(s)", consecutiveFailures);
                        consecutiveFailures = 0;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        consecutiveFailures++;
                        _logger.LogError(ex, "Expired authorization code cleanup failed (attempt {Failures}); retrying in {Delay}",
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

}
