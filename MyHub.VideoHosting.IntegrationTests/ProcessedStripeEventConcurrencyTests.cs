using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-103 on a REAL PostgreSQL: the primary key on ProcessedStripeEvents — not an application-level
    /// SELECT-then-INSERT — is what lets exactly one of several concurrent deliveries of the same Stripe
    /// event through. The in-memory provider the unit suite uses cannot model a unique-violation race.
    ///
    /// <para>
    /// Not run by the PR gate (that workflow runs the unit suite only — this project needs Docker for
    /// Testcontainers), but it runs on any box with a daemon.
    /// </para>
    /// </summary>
    [Collection("app")]
    public class ProcessedStripeEventConcurrencyTests
    {
        private readonly AppFixture _app;

        public ProcessedStripeEventConcurrencyTests(AppFixture app) => _app = app;

        private async Task<StripeEventClaimResult> ClaimInOwnScope(string eventId)
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>()
                .TryClaimAsync(eventId, "checkout.session.completed", TimeSpan.FromMinutes(5));
        }

        [Fact]
        public async Task Concurrent_deliveries_of_one_event_let_exactly_one_through()
        {
            var eventId = "evt_race_" + Guid.NewGuid().ToString("N");

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ClaimInOwnScope(eventId))));

            Assert.Equal(1, results.Count(r => r == StripeEventClaimResult.Claimed));
            Assert.All(results.Where(r => r != StripeEventClaimResult.Claimed),
                r => Assert.Equal(StripeEventClaimResult.InFlight, r));
        }

        [Fact]
        public async Task A_completed_event_is_reported_as_already_processed()
        {
            var eventId = "evt_done_" + Guid.NewGuid().ToString("N");
            Assert.Equal(StripeEventClaimResult.Claimed, await ClaimInOwnScope(eventId));
            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().MarkProcessedAsync(eventId);

            Assert.Equal(StripeEventClaimResult.AlreadyProcessed, await ClaimInOwnScope(eventId));

            using var check = _app.NewScope();
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.ProcessedStripeEvents.CountAsync(e => e.StripeEventId == eventId));
        }

        [Fact]
        public async Task A_duplicate_delivery_logs_no_error_from_ef_or_npgsql()
        {
            // KAN-210: the old Add+SaveChanges claim raised 23505 on PK_ProcessedStripeEvents on every redelivery,
            // and EF Core / Npgsql logged it twice at Error level before the repository classified it. The
            // ON CONFLICT DO NOTHING claim must not raise — standalone or inside the KAN-203 transaction.
            string conn;
            using (var scope = _app.NewScope())
                conn = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()!;

            var logs = new CapturingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            AppDbContext LoggedContext() => new(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(conn, o => o.EnableRetryOnFailure()).UseLoggerFactory(loggerFactory).Options);

            var eventId = "evt_quiet_" + Guid.NewGuid().ToString("N");
            await using (var ctx = LoggedContext())
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                Assert.Equal(StripeEventClaimResult.Claimed, await repo.TryClaimAsync(eventId, "checkout.session.completed", TimeSpan.FromMinutes(5)));
            }
            await using (var ctx = LoggedContext())
                Assert.Equal(StripeEventClaimResult.InFlight,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync(eventId, "checkout.session.completed", TimeSpan.FromMinutes(5)));
            await using (var ctx = LoggedContext())
                await new ProcessedStripeEventRepository(ctx).MarkProcessedAsync(eventId);

            // Duplicate inside the consumer's atomic unit, as StripeMessageReceiver runs it.
            await using (var ctx = LoggedContext())
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                var result = await repo.ExecuteAtomicallyAsync(() => repo.TryClaimAsync(eventId, "checkout.session.completed", TimeSpan.FromMinutes(5)));
                Assert.Equal(StripeEventClaimResult.AlreadyProcessed, result);
            }

            Assert.Empty(logs.AtOrAbove(LogLevel.Error));
            await using (var ctx = LoggedContext())
            {
                var row = await ctx.ProcessedStripeEvents.SingleAsync(e => e.StripeEventId == eventId);
                Assert.Equal("checkout.session.completed", row.RawType);
                Assert.NotNull(row.ProcessedUtc);
            }
        }

        private sealed class CapturingLoggerProvider : ILoggerProvider
        {
            private readonly ConcurrentQueue<(LogLevel Level, string Category, string Message)> _entries = new();

            public IEnumerable<string> AtOrAbove(LogLevel level) =>
                _entries.Where(e => e.Level >= level).Select(e => $"[{e.Level}] {e.Category}: {e.Message}").ToList();

            public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
            public void Dispose() { }

            private sealed class Logger : ILogger
            {
                private readonly CapturingLoggerProvider _owner;
                private readonly string _category;
                public Logger(CapturingLoggerProvider owner, string category) { _owner = owner; _category = category; }
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                    _owner._entries.Enqueue((logLevel, _category, formatter(state, exception)));
            }
        }

        [Fact]
        public async Task Claim_release_reclaim_mark_flow_is_what_reconciliation_reads()
        {
            // KAN-172: the reconciliation job skips an event only when IsProcessedAsync says it COMPLETED — a
            // claim that was released after a failure (or is still in flight) must stay eligible.
            var eventId = "evt_flow_" + Guid.NewGuid().ToString("N");
            async Task<bool> IsProcessed()
            {
                using var scope = _app.NewScope();
                return await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().IsProcessedAsync(eventId);
            }

            Assert.False(await IsProcessed());
            Assert.Equal(StripeEventClaimResult.Claimed, await ClaimInOwnScope(eventId));
            Assert.False(await IsProcessed()); // in flight is not processed

            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().ReleaseAsync(eventId);
            Assert.False(await IsProcessed());

            Assert.Equal(StripeEventClaimResult.Claimed, await ClaimInOwnScope(eventId));
            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().MarkProcessedAsync(eventId);

            Assert.True(await IsProcessed());
            Assert.Equal(StripeEventClaimResult.AlreadyProcessed, await ClaimInOwnScope(eventId));
        }
    }
}
