using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MyHub.VideoHosting.API.Health
{
    /// <summary>
    /// HEAD-bucket probe against R2. /health is polled (Traefik, Docker, an external monitor), and every
    /// probe is a billed R2 operation, so a SUCCESS is reused for <see cref="SuccessCacheDuration"/>.
    /// Failures are never cached: a recovering bucket is reported healthy on the very next poll.
    /// </summary>
    public sealed class R2HealthCheck : IHealthCheck
    {
        public static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromSeconds(30);

        private readonly IStorageHealthProbe _probe;
        private readonly TimeProvider _clock;
        private long _lastSuccessTicks = long.MinValue;

        public R2HealthCheck(IStorageHealthProbe probe, TimeProvider clock)
        {
            _probe = probe;
            _clock = clock;
        }

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            var now = _clock.GetUtcNow().UtcTicks;
            var last = Interlocked.Read(ref _lastSuccessTicks);
            if (last != long.MinValue && now - last < SuccessCacheDuration.Ticks)
                return HealthCheckResult.Healthy();

            await _probe.ProbeAsync(cancellationToken).WaitAsync(cancellationToken);
            Interlocked.Exchange(ref _lastSuccessTicks, now);
            return HealthCheckResult.Healthy();
        }
    }
}
