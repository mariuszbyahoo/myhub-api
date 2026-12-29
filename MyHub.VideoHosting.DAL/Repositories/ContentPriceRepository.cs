using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class ContentPriceRepository : IContentPriceRepository
    {
        private readonly AppDbContext _ctx;
        public ContentPriceRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        public async Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType targetType, Guid targetId, long? unitAmount, string currency)
        {
            var dao = new ContentPrice
            {
                StripePriceId = stripePriceId,
                TargetType = targetType,
                TargetId = targetId,
                Active = true,
                UnitAmount = unitAmount,
                Currency = currency
            };
            _ctx.ContentPrices.Add(dao);
            await _ctx.SaveChangesAsync();
            return dao.Id;
        }

        public async Task<List<string>> DeactivateForTarget(ContentTargetType targetType, Guid targetId)
        {
            var rows = await _ctx.ContentPrices
                .Where(c => c.TargetType == targetType && c.TargetId == targetId && c.Active)
                .ToListAsync();
            foreach (var r in rows) r.Active = false;
            if (rows.Count > 0) await _ctx.SaveChangesAsync();
            return rows.Select(r => r.StripePriceId).ToList();
        }

        public async Task<List<string>> ReplaceActiveForTarget(ContentTargetType targetType, Guid targetId, string stripePriceId, long? unitAmount, string currency)
        {
            // The context runs with EnableRetryOnFailure, which only allows a user transaction inside the
            // execution strategy (the whole unit is replayed on a transient failure).
            var strategy = _ctx.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                List<ContentPrice> rows = new();
                ContentPrice? added = null;
                await using var tx = await _ctx.Database.BeginTransactionAsync();
                try
                {
                    rows = await _ctx.ContentPrices
                        .Where(c => c.TargetType == targetType && c.TargetId == targetId && c.Active)
                        .ToListAsync();
                    foreach (var r in rows) r.Active = false;
                    // Two saves on purpose: the partial unique index (one Active row per target) is checked per
                    // statement, so the old row must be off before the new one goes in.
                    if (rows.Count > 0) await _ctx.SaveChangesAsync();

                    added = new ContentPrice
                    {
                        StripePriceId = stripePriceId,
                        TargetType = targetType,
                        TargetId = targetId,
                        Active = true,
                        UnitAmount = unitAmount,
                        Currency = currency
                    };
                    _ctx.ContentPrices.Add(added);
                    await _ctx.SaveChangesAsync();
                    await tx.CommitAsync();
                    return rows.Select(r => r.StripePriceId).ToList();
                }
                catch
                {
                    // Rolled back: drop the tracked state too, or the next SaveChanges on this scoped context
                    // (or a retry) would re-apply the half-done swap.
                    foreach (var r in rows) _ctx.Entry(r).State = EntityState.Detached;
                    if (added != null) _ctx.Entry(added).State = EntityState.Detached;
                    throw;
                }
            });
        }

        public async Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId)
        {
            var dao = await _ctx.ContentPrices.AsNoTracking()
                .FirstOrDefaultAsync(c => c.StripePriceId == stripePriceId && c.Active);
            return Map(dao);
        }

        // Reconciliation: flip the local Active flag off for a price that Stripe reports inactive (whether
        // deactivated in the Stripe panel or via a price webhook). Returns true if a row was flipped.
        public async Task<bool> DeactivateByStripePriceId(string stripePriceId)
        {
            var rows = await _ctx.ContentPrices
                .Where(c => c.StripePriceId == stripePriceId && c.Active)
                .ToListAsync();
            foreach (var r in rows) r.Active = false;
            if (rows.Count > 0) await _ctx.SaveChangesAsync();
            return rows.Count > 0;
        }

        public async Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType targetType, Guid targetId)
        {
            var dao = await _ctx.ContentPrices.AsNoTracking()
                .FirstOrDefaultAsync(c => c.TargetType == targetType && c.TargetId == targetId && c.Active);
            return Map(dao);
        }

        private static ContentPriceInfo? Map(ContentPrice dao)
        {
            if (dao == null) return null;
            return new ContentPriceInfo
            {
                Id = dao.Id,
                StripePriceId = dao.StripePriceId,
                TargetType = dao.TargetType,
                TargetId = dao.TargetId,
                Active = dao.Active
            };
        }
    }
}
