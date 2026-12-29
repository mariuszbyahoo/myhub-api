using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-103: the Stripe event id is the consumer's single idempotency gate. Two layers:
    /// the repository's claim/complete/release semantics over EF, and the consumer driven through the
    /// MassTransit harness with the REAL repository, so "a second delivery re-runs no branch" is asserted
    /// on the wiring rather than on a mock. The unique-constraint race itself is Postgres behaviour and is
    /// covered by the integration suite (ProcessedStripeEventConcurrencyTests).
    /// </summary>
    public class StripeEventIdempotencyTests
    {
        private static AppDbContext NewContext(string dbName) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        // ── repository ───────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task First_claim_wins_and_a_completed_event_reads_as_already_processed()
        {
            var db = Guid.NewGuid().ToString();
            using (var ctx = NewContext(db))
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                Assert.Equal(StripeEventClaimResult.Claimed, await repo.TryClaimAsync("evt_1", "product.created", TimeSpan.FromMinutes(5)));
                await repo.MarkProcessedAsync("evt_1");
            }
            using (var ctx = NewContext(db))
            {
                Assert.Equal(StripeEventClaimResult.AlreadyProcessed,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_1", "product.created", TimeSpan.FromMinutes(5)));
                var row = await ctx.ProcessedStripeEvents.SingleAsync();
                Assert.Equal("product.created", row.RawType);
                Assert.NotNull(row.ProcessedUtc);
            }
        }

        [Fact]
        public async Task A_duplicate_claim_logs_no_error()
        {
            // KAN-210: a normal redelivery must not surface as an Error-level EF log (alert noise).
            var db = Guid.NewGuid().ToString();
            var logs = new CapturingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            AppDbContext LoggedContext() => new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(db).UseLoggerFactory(loggerFactory).Options);

            using (var ctx = LoggedContext())
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                Assert.Equal(StripeEventClaimResult.Claimed, await repo.TryClaimAsync("evt_dup", null, TimeSpan.FromMinutes(5)));
                await repo.MarkProcessedAsync("evt_dup");
            }
            using (var ctx = LoggedContext())
                Assert.Equal(StripeEventClaimResult.AlreadyProcessed,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_dup", null, TimeSpan.FromMinutes(5)));
            using (var ctx = LoggedContext())
                Assert.Equal(StripeEventClaimResult.Claimed,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_fresh", null, TimeSpan.FromMinutes(5)));
            using (var ctx = LoggedContext())
                Assert.Equal(StripeEventClaimResult.InFlight,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_fresh", null, TimeSpan.FromMinutes(5)));

            Assert.Empty(logs.AtOrAbove(LogLevel.Warning));
        }

        internal sealed class CapturingLoggerProvider : ILoggerProvider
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
        public async Task An_unfinished_fresh_claim_is_in_flight_not_a_duplicate()
        {
            // Acking here would lose the event if the owning delivery then fails.
            var db = Guid.NewGuid().ToString();
            using (var ctx = NewContext(db))
                await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_1", null, TimeSpan.FromMinutes(5));
            using (var ctx = NewContext(db))
                Assert.Equal(StripeEventClaimResult.InFlight,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_1", null, TimeSpan.FromMinutes(5)));
        }

        [Fact]
        public async Task A_stale_claim_left_by_a_crashed_delivery_is_taken_over()
        {
            var db = Guid.NewGuid().ToString();
            using (var ctx = NewContext(db))
            {
                ctx.ProcessedStripeEvents.Add(new ProcessedStripeEvent { StripeEventId = "evt_1", ClaimedUtc = DateTime.UtcNow.AddHours(-1) });
                await ctx.SaveChangesAsync();
            }
            using (var ctx = NewContext(db))
                Assert.Equal(StripeEventClaimResult.Claimed,
                    await new ProcessedStripeEventRepository(ctx).TryClaimAsync("evt_1", "checkout.session.completed", TimeSpan.FromMinutes(5)));
            using (var ctx = NewContext(db))
            {
                var row = await ctx.ProcessedStripeEvents.SingleAsync();
                Assert.True(row.ClaimedUtc > DateTime.UtcNow.AddMinutes(-1));
                Assert.Equal("checkout.session.completed", row.RawType);
            }
        }

        [Fact]
        public async Task A_released_claim_can_be_claimed_again_but_a_processed_row_is_never_released()
        {
            var db = Guid.NewGuid().ToString();
            using (var ctx = NewContext(db))
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                await repo.TryClaimAsync("evt_failed", null, TimeSpan.FromMinutes(5));
                await repo.ReleaseAsync("evt_failed");

                await repo.TryClaimAsync("evt_done", null, TimeSpan.FromMinutes(5));
                await repo.MarkProcessedAsync("evt_done");
                await repo.ReleaseAsync("evt_done");
            }
            using (var ctx = NewContext(db))
            {
                var repo = new ProcessedStripeEventRepository(ctx);
                Assert.Equal(StripeEventClaimResult.Claimed, await repo.TryClaimAsync("evt_failed", null, TimeSpan.FromMinutes(5)));
                Assert.Equal(StripeEventClaimResult.AlreadyProcessed, await repo.TryClaimAsync("evt_done", null, TimeSpan.FromMinutes(5)));
            }
        }

        // ── consumer ─────────────────────────────────────────────────────────────────────────────

        // A stuck harness must fail its own test, not hang the whole suite (KAN-260).
        private const int HarnessTestTimeoutMs = 60_000;
        private static readonly TimeSpan HarnessStopTimeout = TimeSpan.FromSeconds(15);

        private static PaymentWebhookEvent ProductEvent(string? eventId) => new()
        {
            Type = PaymentEventType.ProductUpserted,
            RawType = "product.updated",
            EventId = eventId,
            AccountId = "acct_test",
            ProductId = "prod_1",
            ProductName = "Plan",
        };

        // Publishes each message in turn through one harness (one shared database), waiting for each to be
        // consumed before the next — i.e. sequential redeliveries. Returns the per-message fault (null = ack).
        private static async Task<Exception?[]> Deliver(PaymentWebhookEvent evt, CountingPlanService plans, string dbName,
            bool belongsToThisDeploy = true, params StripeEventDTO[] messages)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IBackgroundJobClient>(new StripeWebhookFailLoudTests.FakeBackgroundJobClient());
            services.AddScoped<IPaymentProvider>(_ => new OwnershipAwareProvider(evt, belongsToThisDeploy));
            services.AddScoped<IUsersRepository>(_ => new StripeWebhookFailLoudTests.FakeUsersRepository(null));
            services.AddScoped<ISubscriptionPlanService>(_ => plans);
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            services.AddScoped<IProcessedStripeEventRepository, ProcessedStripeEventRepository>();
            services.AddMassTransitTestHarness(x => x.AddConsumer<StripeMessageReceiver>());

            await using var provider = services.BuildServiceProvider();
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                var faults = new Exception?[messages.Length];
                for (var i = 0; i < messages.Length; i++)
                {
                    var id = NewId.NextGuid();
                    await harness.Bus.Publish(messages[i], ctx => ctx.MessageId = id);
                    // Polled, not Consumed.Any: the duplicate-claim path (EF in-memory key clash) can outlast the
                    // harness's ~1 s inactivity window on a cold run (KAN-202).
                    Assert.True(await harness.WaitForConsumed<StripeEventDTO>(id), "message was never consumed");
                    faults[i] = harness.Consumed.Select<StripeEventDTO>(x => x.Context.MessageId == id).First().Exception;
                }
                return faults;
            }
            finally
            {
                await harness.Stop().WaitAsync(HarnessStopTimeout);
            }
        }

        private static StripeEventDTO Message(string? mailboxEventId = null) =>
            new() { StripeSignature = "sig", JsonRequestBody = "{}", StripeEventId = mailboxEventId };

        private static async Task<ProcessedStripeEvent[]> Rows(string dbName)
        {
            using var ctx = NewContext(dbName);
            return await ctx.ProcessedStripeEvents.ToArrayAsync();
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task A_second_delivery_of_the_same_event_is_acked_without_re_running_the_branch()
        {
            var db = Guid.NewGuid().ToString();
            var plans = new CountingPlanService();

            var faults = await Deliver(ProductEvent("evt_dup"), plans, db, true, Message("evt_dup"), Message("evt_dup"));

            Assert.All(faults, Assert.Null);
            Assert.Equal(1, plans.Upserts);
            var row = Assert.Single(await Rows(db));
            Assert.Equal("evt_dup", row.StripeEventId);
            Assert.NotNull(row.ProcessedUtc);
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task A_message_from_an_older_mailbox_without_an_id_on_the_DTO_is_still_gated_on_the_verified_id()
        {
            var db = Guid.NewGuid().ToString();
            var plans = new CountingPlanService();

            var faults = await Deliver(ProductEvent("evt_old"), plans, db, true, Message(), Message());

            Assert.All(faults, Assert.Null);
            Assert.Equal(1, plans.Upserts);
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task An_event_with_no_id_at_all_still_processes_via_the_per_branch_guards()
        {
            var db = Guid.NewGuid().ToString();
            var plans = new CountingPlanService();

            var faults = await Deliver(ProductEvent(null), plans, db, true, Message(), Message());

            Assert.All(faults, Assert.Null);
            Assert.Equal(2, plans.Upserts); // ungated: the (naturally idempotent) branch ran both times
            Assert.Empty(await Rows(db));
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task An_event_for_another_Stripe_account_is_NOT_recorded_as_processed()
        {
            var db = Guid.NewGuid().ToString();
            var plans = new CountingPlanService();

            var faults = await Deliver(ProductEvent("evt_foreign"), plans, db, belongsToThisDeploy: false, Message("evt_foreign"));

            Assert.Null(faults[0]);
            Assert.Equal(0, plans.Upserts);
            Assert.Empty(await Rows(db));
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task A_failed_attempt_releases_its_claim_so_the_redelivery_processes_it()
        {
            // The hazard of recording "processed" up front: a transient failure would make the retry look
            // like a duplicate, and the event would be acked and lost.
            var db = Guid.NewGuid().ToString();
            var plans = new CountingPlanService { FailuresBeforeSuccess = 1 };

            var faults = await Deliver(ProductEvent("evt_retry"), plans, db, true, Message("evt_retry"), Message("evt_retry"));

            Assert.NotNull(faults[0]);   // transient failure surfaced for MassTransit to redeliver
            Assert.Null(faults[1]);      // the redelivery was NOT mistaken for a duplicate
            Assert.Equal(1, plans.Upserts);
            Assert.NotNull(Assert.Single(await Rows(db)).ProcessedUtc);
        }

        [Fact(Timeout = HarnessTestTimeoutMs)]
        public async Task A_delivery_racing_an_unfinished_claim_faults_for_retry_instead_of_acking()
        {
            var db = Guid.NewGuid().ToString();
            using (var ctx = NewContext(db))
            {
                ctx.ProcessedStripeEvents.Add(new ProcessedStripeEvent { StripeEventId = "evt_busy", ClaimedUtc = DateTime.UtcNow });
                await ctx.SaveChangesAsync();
            }
            var plans = new CountingPlanService();

            var faults = await Deliver(ProductEvent("evt_busy"), plans, db, true, Message("evt_busy"));

            Assert.IsType<StripeEventInFlightException>(faults[0]);
            Assert.Equal(0, plans.Upserts);
            Assert.Null(Assert.Single(await Rows(db)).ProcessedUtc); // the other delivery's claim is untouched
        }

        // ── fakes ────────────────────────────────────────────────────────────────────────────────

        private sealed class CountingPlanService : ISubscriptionPlanService
        {
            private int _upserts;
            private int _failuresLeft = -1;
            public int Upserts => _upserts;
            public int FailuresBeforeSuccess { set => _failuresLeft = value; }

            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto subscriptionPlan)
            {
                if (_failuresLeft > 0)
                {
                    _failuresLeft--;
                    throw new TimeoutException("simulated transient DB failure");
                }
                Interlocked.Increment(ref _upserts);
                return Task.FromResult(subscriptionPlan);
            }

            public Task<bool> HasAnyProduct() => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> FetchSubscriptionPlanById(string subscriptionPlanId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> FetchSubscriptionPlan() => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpdateSubscriptionPlan(SubscriptionPlanDto subscriptionPlan) => throw new NotImplementedException();
            public Task<int> DeleteSubscriptionPlan(string subscriptionPlanId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> SaveSubscriptionPlan(SubscriptionPlanDto subscriptionPlan) => throw new NotImplementedException();
        }

        private sealed class OwnershipAwareProvider : IPaymentProvider
        {
            private readonly PaymentWebhookEvent _evt;
            private readonly bool _owns;
            public OwnershipAwareProvider(PaymentWebhookEvent evt, bool owns) { _evt = evt; _owns = owns; }
            public PaymentMode Mode => PaymentMode.Connect;
            public bool IsEnabled => true;
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => _evt;
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => _evt;
            public Task<System.Collections.Generic.IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, System.Collections.Generic.IReadOnlyCollection<string> rawTypes, System.Threading.CancellationToken ct = default) => throw new NotImplementedException();
            public bool EventBelongsToThisDeploy(string? eventAccountId) => _owns;
            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> HasActiveSubscriptionAsync(string customerId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) => throw new NotImplementedException();
            public Task<bool> RefundLatestPaymentAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> RefundPaymentAsync(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscriptionsAsync(string customerId) => throw new NotImplementedException();
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId) => throw new NotImplementedException();
        }
    }
}
