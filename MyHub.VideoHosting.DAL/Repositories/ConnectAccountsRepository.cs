using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;


namespace MyHub.VideoHosting.DAL.Repositories
{
    public class ConnectAccountsRepository : IConnectAccountsRepository
    {
        private readonly AppDbContext _ctx;
        private readonly IConfiguration _configuration;
        private readonly ILogger<ConnectAccountsRepository> _logger;
        public ConnectAccountsRepository(AppDbContext ctx, IConfiguration configuration, ILogger<ConnectAccountsRepository> logger)
        {
            _ctx = ctx;
            _configuration = configuration;
            _logger = logger;
        }
        public string GetConnectedAccountId()
        {
            _logger.LogInformation("Collecting StripeConnectAccountId");
            var record = _ctx.StripeConfig.FirstOrDefault();
            _logger.LogInformation($"Collected StripeConnectAccountId: {record?.StripeConnectedAccountId}");
            if (record == null) return string.Empty;
            return record.StripeConnectedAccountId;
        }

        public async Task EnsureSaved(string accountId)
        {
            // KAN-171: the lookup used to compare the row's Guid key with the Stripe account id string,
            // so it never matched and every call wiped the table (resetting DateCreated), with delete
            // errors swallowed. Match on StripeConnectedAccountId and only remove rows for other accounts.
            if (string.IsNullOrWhiteSpace(accountId))
            {
                _logger.LogWarning("EnsureSaved called without a Stripe connected account id - stored accounts left untouched");
                return;
            }

            try
            {
                var rows = await _ctx.StripeConfig.ToListAsync();
                var existing = rows
                    .Where(r => string.Equals(r.StripeConnectedAccountId, accountId, StringComparison.Ordinal))
                    .OrderBy(r => r.DateCreated)
                    .FirstOrDefault();

                var stale = rows.Where(r => r != existing).ToList();
                if (stale.Count > 0)
                {
                    _logger.LogInformation($"Removing {stale.Count} StripeConfig row(s) not matching connected account {accountId}");
                    _ctx.StripeConfig.RemoveRange(stale);
                }

                if (existing == null)
                {
                    _ctx.StripeConfig.Add(new DAL.DAOs.StripeConfig { Id = Guid.NewGuid(), StripeConnectedAccountId = accountId, DateCreated = DateTime.UtcNow });
                }

                // Removal and insert commit together, so a failure can't leave the table empty.
                await _ctx.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to save Stripe connected account {accountId} to the database");
                throw;
            }
        }

        public async Task<bool> CanBeQueriedOnStripe(string accountId)
        {
            var lookup = await _ctx.StripeConfig.Where(a => a.StripeConnectedAccountId.Equals(accountId)).FirstOrDefaultAsync();
            if (lookup == null) return true;
            else return DateTime.UtcNow - lookup.DateCreated > TimeSpan.FromMinutes(1);
        }
    }
}
