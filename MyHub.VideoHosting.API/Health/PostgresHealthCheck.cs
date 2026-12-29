using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MyHub.VideoHosting.API.Health
{
    /// <summary>
    /// Runs <c>SELECT 1</c> through the application's own DbContext — a real query round-trip, not just a
    /// pooled connection open, so a server that accepts TCP but cannot execute statements still fails.
    /// </summary>
    public sealed class PostgresHealthCheck : IHealthCheck
    {
        private readonly AppDbContext _db;

        public PostgresHealthCheck(AppDbContext db) => _db = db;

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            // WaitAsync: the registration timeout cancels the token; this guarantees the probe returns even
            // if the provider ignores cancellation mid-connect.
            await _db.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken).WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }
}
