using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // KAN-171: EnsureSaved compared the row's Guid key with the Stripe account id string, so the lookup
    // never matched and both branches of the delete loop removed every row; delete errors were swallowed.
    public class ConnectAccountsRepositoryTests
    {
        private static DbContextOptions<AppDbContext> NewOptions() =>
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        private static ConnectAccountsRepository Repo(AppDbContext ctx, CapturingLogger? logger = null) =>
            new ConnectAccountsRepository(ctx, new ConfigurationBuilder().Build(), logger ?? new CapturingLogger());

        private static StripeConfig Row(string accountId, DateTime created) =>
            new StripeConfig { Id = Guid.NewGuid(), StripeConnectedAccountId = accountId, DateCreated = created };

        [Fact]
        public async Task EnsureSaved_with_the_stored_account_finds_the_row_and_keeps_it_unchanged()
        {
            using var ctx = new AppDbContext(NewOptions());
            var stored = Row("acct_KEEP", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            ctx.StripeConfig.Add(stored);
            ctx.SaveChanges();

            await Repo(ctx).EnsureSaved("acct_KEEP");

            var row = Assert.Single(ctx.StripeConfig.AsNoTracking().ToList());
            Assert.Equal(stored.Id, row.Id);
            Assert.Equal(stored.DateCreated, row.DateCreated);
        }

        [Fact]
        public async Task EnsureSaved_removes_exactly_the_stale_row_and_the_matching_row_survives()
        {
            using var ctx = new AppDbContext(NewOptions());
            var keep = Row("acct_KEEP", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var stale = Row("acct_STALE", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
            ctx.StripeConfig.AddRange(keep, stale);
            ctx.SaveChanges();

            await Repo(ctx).EnsureSaved("acct_KEEP");

            var row = Assert.Single(ctx.StripeConfig.AsNoTracking().ToList());
            Assert.Equal(keep.Id, row.Id);
            Assert.Equal("acct_KEEP", row.StripeConnectedAccountId);
            Assert.Equal(keep.DateCreated, row.DateCreated);
        }

        [Fact]
        public async Task EnsureSaved_with_a_new_account_replaces_the_previous_one()
        {
            using var ctx = new AppDbContext(NewOptions());
            ctx.StripeConfig.Add(Row("acct_OLD", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            ctx.SaveChanges();

            await Repo(ctx).EnsureSaved("acct_NEW");

            var row = Assert.Single(ctx.StripeConfig.AsNoTracking().ToList());
            Assert.Equal("acct_NEW", row.StripeConnectedAccountId);
        }

        [Fact]
        public async Task EnsureSaved_on_an_empty_table_saves_the_account()
        {
            using var ctx = new AppDbContext(NewOptions());

            await Repo(ctx).EnsureSaved("acct_FIRST");

            var row = Assert.Single(ctx.StripeConfig.AsNoTracking().ToList());
            Assert.Equal("acct_FIRST", row.StripeConnectedAccountId);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task EnsureSaved_without_an_account_id_leaves_stored_rows_untouched(string? accountId)
        {
            using var ctx = new AppDbContext(NewOptions());
            var stored = Row("acct_KEEP", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            ctx.StripeConfig.Add(stored);
            ctx.SaveChanges();

            await Repo(ctx).EnsureSaved(accountId!);

            var row = Assert.Single(ctx.StripeConfig.AsNoTracking().ToList());
            Assert.Equal(stored.Id, row.Id);
        }

        [Fact]
        public async Task EnsureSaved_logs_and_rethrows_database_errors()
        {
            var options = NewOptions();
            using (var seed = new AppDbContext(options))
            {
                seed.StripeConfig.Add(Row("acct_OLD", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
                seed.SaveChanges();
            }
            var logger = new CapturingLogger();
            using var ctx = new FailingSaveContext(options);

            await Assert.ThrowsAsync<DbUpdateException>(() => Repo(ctx, logger).EnsureSaved("acct_NEW"));

            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Exception is DbUpdateException);
            using var verify = new AppDbContext(options);
            Assert.Equal("acct_OLD", Assert.Single(verify.StripeConfig.ToList()).StripeConnectedAccountId);
        }

        private sealed class FailingSaveContext : AppDbContext
        {
            public FailingSaveContext(DbContextOptions<AppDbContext> options) : base(options) { }
            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
                throw new DbUpdateException("simulated failure");
            public override int SaveChanges() => throw new DbUpdateException("simulated failure");
        }

        private sealed record LogEntry(LogLevel Level, Exception? Exception);

        private sealed class CapturingLogger : ILogger<ConnectAccountsRepository>
        {
            public List<LogEntry> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add(new LogEntry(logLevel, exception));
        }
    }
}
