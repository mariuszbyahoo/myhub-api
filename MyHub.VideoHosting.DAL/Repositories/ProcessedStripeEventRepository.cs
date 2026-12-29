using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>
    /// See <see cref="IProcessedStripeEventRepository"/> and <see cref="ProcessedStripeEvent"/>. The INSERT
    /// is the gate: the row is only read AFTER losing the insert, to classify the loss (done vs in flight),
    /// never to decide whether to insert.
    /// </summary>
    public class ProcessedStripeEventRepository : IProcessedStripeEventRepository
    {
        private readonly AppDbContext _context;

        public ProcessedStripeEventRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<StripeEventClaimResult> TryClaimAsync(string stripeEventId, string? rawType, TimeSpan staleAfter, CancellationToken ct = default)
        {
            var now = DateTime.UtcNow;
            if (!await TryInsertClaimAsync(stripeEventId, rawType, now, ct))
                return await ClassifyLostClaimAsync(stripeEventId, rawType, now, staleAfter, ct);
            return StripeEventClaimResult.Claimed;
        }

        /// <summary>
        /// The gate. Returns false when a row for the event already exists — WITHOUT raising.
        ///
        /// <para>
        /// KAN-210: on PostgreSQL this is <c>INSERT … ON CONFLICT ("StripeEventId") DO NOTHING</c>, not an
        /// EF Add + SaveChanges. The old form let the PK clash (23505) surface as an exception that was then
        /// caught and classified, which was correct but made EF Core / Npgsql log two Error-level lines
        /// ("Failed executing DbCommand", "An exception occurred in the database while saving changes") on
        /// every ordinary Stripe redelivery — pure alert noise. The semantics are unchanged: the primary key
        /// still decides the race, and inside an <see cref="ExecuteAtomicallyAsync{T}"/> transaction a
        /// concurrent delivery's INSERT still blocks on the uncommitted row's key lock until that transaction
        /// commits (→ it does nothing and reads the committed outcome) or rolls back (→ it inserts and claims).
        /// No exception also means no aborted statement, so no savepoint rollback is needed any more.
        /// </para>
        /// </summary>
        private async Task<bool> TryInsertClaimAsync(string stripeEventId, string? rawType, DateTime now, CancellationToken ct)
        {
            if (_context.Database.IsRelational())
            {
                var inserted = await _context.Database.ExecuteSqlInterpolatedAsync(
                    $@"INSERT INTO ""ProcessedStripeEvents"" (""StripeEventId"", ""RawType"", ""ClaimedUtc"", ""ProcessedUtc"")
                       VALUES ({stripeEventId}, {rawType}, {now}, NULL)
                       ON CONFLICT (""StripeEventId"") DO NOTHING", ct);
                return inserted == 1;
            }

            // In-memory provider (unit suite only): it cannot express ON CONFLICT, and it reports a key clash as
            // an ArgumentException after logging it at Error level. There are no real concurrent writers here,
            // so look first, then insert; the catch only covers the theoretical race inside one test process.
            if (await _context.ProcessedStripeEvents.AnyAsync(e => e.StripeEventId == stripeEventId, ct))
                return false;
            var claim = new ProcessedStripeEvent { StripeEventId = stripeEventId, RawType = rawType, ClaimedUtc = now };
            _context.ProcessedStripeEvents.Add(claim);
            try
            {
                await _context.SaveChangesAsync(ct);
                return true;
            }
            catch (ArgumentException)
            {
                _context.Entry(claim).State = EntityState.Detached;
                return false;
            }
        }

        private async Task<StripeEventClaimResult> ClassifyLostClaimAsync(string stripeEventId, string? rawType, DateTime now, TimeSpan staleAfter, CancellationToken ct)
        {
            var existing = await _context.ProcessedStripeEvents.FirstOrDefaultAsync(e => e.StripeEventId == stripeEventId, ct);
            // The conflicting row vanished between the insert and this read: its owner released the claim after
            // a failure. Report in flight — the consumer treats that as transient and the retry claims it afresh.
            if (existing == null) return StripeEventClaimResult.InFlight;

            if (existing.ProcessedUtc != null) return StripeEventClaimResult.AlreadyProcessed;
            if (existing.ClaimedUtc > now - staleAfter) return StripeEventClaimResult.InFlight;

            // Stale claim: its owner died without completing or releasing. Take it over. ClaimedUtc is a
            // concurrency token, so if two redeliveries race for the same stale claim only one UPDATE
            // matches the value both of them read; the loser sees it as in flight.
            existing.ClaimedUtc = now;
            existing.RawType ??= rawType;
            try
            {
                await _context.SaveChangesAsync(ct);
                return StripeEventClaimResult.Claimed;
            }
            catch (DbUpdateConcurrencyException)
            {
                _context.Entry(existing).State = EntityState.Detached;
                return StripeEventClaimResult.InFlight;
            }
        }

        public async Task MarkProcessedAsync(string stripeEventId, CancellationToken ct = default)
        {
            var row = await _context.ProcessedStripeEvents.FirstOrDefaultAsync(e => e.StripeEventId == stripeEventId, ct);
            if (row == null)
            {
                // Our claim vanished (released by a racing failure path) — re-record rather than lose the
                // fact that this event has now been applied.
                _context.ProcessedStripeEvents.Add(new ProcessedStripeEvent { StripeEventId = stripeEventId, ClaimedUtc = DateTime.UtcNow, ProcessedUtc = DateTime.UtcNow });
            }
            else
            {
                row.ProcessedUtc = DateTime.UtcNow;
            }
            await _context.SaveChangesAsync(ct);
        }

        public async Task ReleaseAsync(string stripeEventId, CancellationToken ct = default)
        {
            var row = await _context.ProcessedStripeEvents.FirstOrDefaultAsync(e => e.StripeEventId == stripeEventId, ct);
            if (row == null || row.ProcessedUtc != null) return;

            _context.ProcessedStripeEvents.Remove(row);
            await _context.SaveChangesAsync(ct);
        }

        public async Task<T> ExecuteAtomicallyAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
        {
            // In-memory provider (unit suite): no transactions to open. An enclosing transaction (a caller
            // that already opened one): join it rather than nest.
            if (!_context.Database.IsRelational() || _context.Database.CurrentTransaction != null)
                return await work();

            // The context runs with EnableRetryOnFailure, which only allows a user transaction inside the
            // execution strategy; on a transient failure the WHOLE unit is replayed on a fresh transaction.
            //
            // Concurrency: inside this transaction the claim INSERT holds the row's key lock until commit, so
            // a concurrent delivery of the same event blocks on its own INSERT and then sees the committed
            // outcome — processed (ack as duplicate) or rolled back (it claims and processes it itself).
            // The claim INSERT uses ON CONFLICT DO NOTHING (KAN-210), so a lost claim never aborts the
            // transaction and the classifying read after it runs normally.
            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _context.Database.BeginTransactionAsync(ct);
                try
                {
                    var result = await work();
                    await tx.CommitAsync(ct);
                    return result;
                }
                catch
                {
                    // Rolled back on dispose. Drop the tracked state too, or a replay (or a later save on this
                    // scoped context) would re-send the rolled-back changes.
                    _context.ChangeTracker.Clear();
                    throw;
                }
            });
        }

        public Task<bool> IsProcessedAsync(string stripeEventId, CancellationToken ct = default) =>
            _context.ProcessedStripeEvents.AsNoTracking()
                .AnyAsync(e => e.StripeEventId == stripeEventId && e.ProcessedUtc != null, ct);
    }
}
