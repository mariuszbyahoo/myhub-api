using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class InvoiceNumsRepository : IInvoiceNumsRepository
    {
        /// <summary>
        /// Key of the transaction-scoped Postgres advisory lock that serialises invoice-number allocation
        /// across every API instance. Arbitrary constant; it only has to be unique among the app's advisory locks.
        /// </summary>
        internal const long AllocationLockKey = 0x4D79487562_0186; // "MyHub" + KAN-186

        private readonly AppDbContext _ctx;

        public InvoiceNumsRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        /// <summary>
        /// Allocates the next invoice number in the existing format <c>ddMMyyyy/N</c> (UTC date, N restarts at 1
        /// every day and has no gaps).
        /// <para>
        /// KAN-186: this used to be count-then-insert with no transaction, so two concurrent invoices (redelivered
        /// webhooks, simultaneous renewals) could read the same count and collide on the primary key. Allocation now
        /// runs in a transaction holding <c>pg_advisory_xact_lock</c>, so read-max-then-insert is atomic: callers
        /// queue on the lock instead of racing, and the lock is released by the commit/rollback itself. A Postgres
        /// sequence was not used because it cannot reset per day and is not gap-free.
        /// </para>
        /// </summary>
        public async Task<string> GetNewNumber()
        {
            // The context is configured with EnableRetryOnFailure, so a user transaction must run inside the
            // execution strategy; the whole unit (lock, read, insert, commit) is replayed on a transient failure.
            var strategy = _ctx.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _ctx.Database.BeginTransactionAsync();
                await _ctx.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", AllocationLockKey);

                // Read the date only after the lock is held, so the prefix matches the rows we are about to read.
                var prefix = DateTime.UtcNow.ToString("ddMMyyyy") + "/";
                var todaysIds = await _ctx.InvoiceNums.AsNoTracking()
                                          .Where(inv => inv.Id.StartsWith(prefix))
                                          .Select(inv => inv.Id)
                                          .ToListAsync();
                // Max rather than count: identical while numbers are contiguous, and still collision-free if a row
                // were ever removed.
                var next = todaysIds.Select(id => int.TryParse(id.AsSpan(prefix.Length), out var n) ? n : 0)
                                    .DefaultIfEmpty(0)
                                    .Max() + 1;
                var newInvoiceNum = prefix + next;

                // Raw insert instead of the change tracker: a replayed attempt must not carry a stale tracked entity.
                await _ctx.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"InvoiceNums\" (\"Id\") VALUES ({newInvoiceNum})");
                await tx.CommitAsync();
                return newInvoiceNum;
            });
        }
    }
}
