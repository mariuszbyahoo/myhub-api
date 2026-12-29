using System.Threading.RateLimiting;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// Fixed-window limits keyed by the AUTHENTICATED user id, for endpoints whose fair-use unit is the account
    /// rather than the client IP (KAN-162 PUT /me/progress). The <see cref="RateLimitingExtensions"/> middleware runs
    /// before authentication and so cannot partition by user; controllers call <see cref="TryAcquire"/> after
    /// JwtBearer has validated the caller, so a client cannot pick its own bucket.
    /// <para>
    /// Limits are the same <c>RateLimiting:&lt;Policy&gt;</c> settings as the middleware policies
    /// (<see cref="RateLimitSettings"/>). Buckets live in process memory (a restart resets them) and idle buckets
    /// are reclaimed by the partitioned limiter.
    /// </para>
    /// </summary>
    public sealed class PerUserRateLimiter : IDisposable
    {
        private readonly PartitionedRateLimiter<(string Policy, string UserId)> _limiter;

        public PerUserRateLimiter(RateLimitSettings settings)
        {
            _limiter = PartitionedRateLimiter.Create<(string Policy, string UserId), (string Policy, string UserId)>(key =>
            {
                var limits = settings[key.Policy];
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limits.PermitLimit,
                    Window = TimeSpan.FromSeconds(limits.WindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });
        }

        /// <summary>
        /// Takes one permit from <paramref name="userId"/>'s bucket of <paramref name="policy"/>. FALSE = over the
        /// limit; <paramref name="retryAfterSeconds"/> then carries the wait (whole seconds, at least 1) when known.
        /// </summary>
        /// <param name="userId">The validated user id; case-normalised here so one account has one bucket.</param>
        public bool TryAcquire(string policy, string userId, out int? retryAfterSeconds)
        {
            using var lease = _limiter.AttemptAcquire((policy, userId.ToLowerInvariant()));
            retryAfterSeconds = null;
            if (lease.IsAcquired) return true;
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            return false;
        }

        public void Dispose() => _limiter.Dispose();
    }
}
