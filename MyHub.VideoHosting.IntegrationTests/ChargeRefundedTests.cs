using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// charge.refunded on a REAL PostgreSQL, using only what the event carries (payment intent, amount,
    /// amount_refunded, refunded). A payment intent that matches an entitlement is a one-off purchase: a full
    /// refund withdraws it and never touches the subscription. A payment intent that matches nothing is treated as
    /// a subscription payment: a full refund ends the subscription access as before. A partial refund, or a charge
    /// without a payment intent, changes nothing. Also the in-app withdrawal, whose own refund event can arrive
    /// before or after the withdrawal marks the entitlement.
    /// </summary>
    [Collection("app")]
    public class ChargeRefundedTests
    {
        private const long Amount = 4900;
        private static readonly DateTime SubscriptionStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly AppFixture _app;
        private readonly CapturingLoggerProvider _logs = new();

        public ChargeRefundedTests(AppFixture app) => _app = app;

        // ---------- 1. one-off purchase ----------

        [Fact]
        public async Task A_full_refund_of_a_one_off_purchase_withdraws_its_entitlement_and_leaves_the_subscription_alone()
        {
            var buyer = await SeedAsync(withEntitlement: true);
            var before = await DatesAsync(buyer.UserId);

            await DeliverAsync(Refund(buyer, full: true));

            Assert.NotNull((await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc);
            Assert.Equal(before, await DatesAsync(buyer.UserId));
        }

        [Fact]
        public async Task A_full_refund_of_an_already_withdrawn_one_off_purchase_keeps_the_first_withdrawal()
        {
            var firstWithdrawal = DateTime.UtcNow.AddDays(-2);
            var buyer = await SeedAsync(withEntitlement: true, withdrawnAtUtc: firstWithdrawal);
            var before = await DatesAsync(buyer.UserId);
            var stamped = (await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc;

            await DeliverAsync(Refund(buyer, full: true));

            Assert.Equal(stamped, (await EntitlementAsync(buyer.EntitlementId.Value)).WithdrawnAtUtc);
            Assert.Equal(before, await DatesAsync(buyer.UserId));
        }

        [Fact]
        public async Task A_partial_refund_of_a_one_off_purchase_changes_nothing_and_logs_information()
        {
            var buyer = await SeedAsync(withEntitlement: true);
            var before = await DatesAsync(buyer.UserId);
            var evt = Refund(buyer, full: false);

            await DeliverAsync(evt);

            Assert.Null((await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc);
            Assert.Equal(before, await DatesAsync(buyer.UserId));
            Assert.Contains(ReceiverLogs(), e => e.Level == LogLevel.Information && e.Message.Contains("Partial refund") && e.Message.Contains(evt.PaymentReference!));
        }

        // ---------- 2. no entitlement: a subscription payment ----------

        [Fact]
        public async Task A_full_refund_matching_no_entitlement_ends_the_subscription_access()
        {
            var buyer = await SeedAsync(withEntitlement: false);
            var deliveredAt = DateTime.UtcNow;

            await DeliverAsync(Refund(buyer, full: true));

            // Exactly what the handler has always written: start and end one hour in the past.
            var (start, end) = await DatesAsync(buyer.UserId);
            var low = deliveredAt.AddHours(-1).AddSeconds(-5);
            var high = DateTime.UtcNow.AddHours(-1).AddSeconds(5);
            Assert.InRange(start, low, high);
            Assert.InRange(end, low, high);
        }

        [Fact]
        public async Task A_partial_refund_matching_no_entitlement_changes_nothing_and_logs_information()
        {
            var buyer = await SeedAsync(withEntitlement: false);
            var before = await DatesAsync(buyer.UserId);
            var evt = Refund(buyer, full: false);

            await DeliverAsync(evt);

            Assert.Equal(before, await DatesAsync(buyer.UserId));
            Assert.Contains(ReceiverLogs(), e => e.Level == LogLevel.Information && e.Message.Contains("Partial refund") && e.Message.Contains(evt.PaymentReference!));
        }

        // ---------- 3. no payment intent ----------

        [Fact]
        public async Task A_charge_without_a_payment_intent_changes_nothing_and_warns_with_the_event_id_only()
        {
            var buyer = await SeedAsync(withEntitlement: true);
            var before = await DatesAsync(buyer.UserId);
            var evt = Refund(buyer, full: true);
            evt.PaymentReference = null;

            await DeliverAsync(evt);

            Assert.Null((await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc);
            Assert.Equal(before, await DatesAsync(buyer.UserId));
            var warning = Assert.Single(ReceiverLogs(), e => e.Level == LogLevel.Warning);
            Assert.Contains(evt.EventId!, warning.Message);
            Assert.DoesNotContain(buyer.CustomerId, warning.Message);
        }

        // ---------- 4. the same event twice ----------

        [Fact]
        public async Task The_same_one_off_refund_delivered_twice_changes_nothing_the_second_time()
        {
            var buyer = await SeedAsync(withEntitlement: true);
            var evt = Refund(buyer, full: true);

            await DeliverAsync(evt);
            var afterFirst = (await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc;
            var datesAfterFirst = await DatesAsync(buyer.UserId);
            await DeliverAsync(evt);

            Assert.NotNull(afterFirst);
            Assert.Equal(afterFirst, (await EntitlementAsync(buyer.EntitlementId.Value)).WithdrawnAtUtc);
            Assert.Equal(datesAfterFirst, await DatesAsync(buyer.UserId));
        }

        [Fact]
        public async Task The_same_subscription_refund_delivered_twice_changes_nothing_the_second_time()
        {
            var buyer = await SeedAsync(withEntitlement: false);
            var evt = Refund(buyer, full: true);

            await DeliverAsync(evt);
            var afterFirst = await DatesAsync(buyer.UserId);
            await Task.Delay(20);   // a second write would carry a later "now - 1 h"
            await DeliverAsync(evt);

            Assert.Equal(afterFirst, await DatesAsync(buyer.UserId));
        }

        // ---------- 5. in-app withdrawal, both orders ----------

        [Fact]
        public async Task A_withdrawal_whose_refund_event_arrives_after_the_mark_ends_with_one_withdrawn_entitlement()
        {
            var buyer = await SeedAsync(withEntitlement: true, accessFromUtc: DateTime.UtcNow.AddDays(10));
            var before = await DatesAsync(buyer.UserId);
            var evt = Refund(buyer, full: true);

            var result = await WithdrawAsync(buyer, onRefund: () => Task.CompletedTask);
            var marked = (await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc;
            await DeliverAsync(evt);

            Assert.True(result.Succeeded);
            Assert.NotNull(marked);
            Assert.Equal(marked, (await EntitlementAsync(buyer.EntitlementId.Value)).WithdrawnAtUtc);
            Assert.Equal(1, await WithdrawnCountAsync(buyer.UserId));
            Assert.Equal(before, await DatesAsync(buyer.UserId));
            Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Error);
        }

        [Fact]
        public async Task A_withdrawal_whose_refund_event_arrives_before_the_mark_ends_with_one_withdrawn_entitlement()
        {
            var buyer = await SeedAsync(withEntitlement: true, accessFromUtc: DateTime.UtcNow.AddDays(10));
            var before = await DatesAsync(buyer.UserId);
            var evt = Refund(buyer, full: true);

            // The provider accepts the refund and its webhook is processed before RefundPayment returns.
            var result = await WithdrawAsync(buyer, onRefund: () => DeliverAsync(evt));

            Assert.True(result.Succeeded);
            Assert.Equal(WithdrawalOutcome.Withdrawn, result.Outcome);
            var stored = (await EntitlementAsync(buyer.EntitlementId!.Value)).WithdrawnAtUtc;
            Assert.NotNull(stored);
            Assert.Equal(stored, result.WithdrawnAtUtc);
            Assert.Equal(1, await WithdrawnCountAsync(buyer.UserId));
            Assert.Equal(before, await DatesAsync(buyer.UserId));
            Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Error);
        }

        // ---------- EntitlementRepository.GetByPaymentReference ----------

        [Fact]
        public async Task GetByPaymentReference_returns_the_entitlement_that_payment_granted()
        {
            var buyer = await SeedAsync(withEntitlement: true);

            var found = await RepositoryCallAsync(r => r.GetByPaymentReference(buyer.PaymentReference));

            Assert.NotNull(found);
            Assert.Equal(buyer.EntitlementId, found!.Id);
            Assert.Equal(buyer.UserId, found.UserId);
            Assert.Equal(buyer.PaymentReference, found.PaymentReference);
            Assert.Null(found.WithdrawnAtUtc);
        }

        [Fact]
        public async Task GetByPaymentReference_returns_null_for_a_payment_no_entitlement_carries()
        {
            await SeedAsync(withEntitlement: true);

            Assert.Null(await RepositoryCallAsync(r => r.GetByPaymentReference("pi_unknown_" + Guid.NewGuid().ToString("N"))));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task GetByPaymentReference_returns_null_for_a_blank_reference(string? reference)
        {
            Assert.Null(await RepositoryCallAsync(r => r.GetByPaymentReference(reference)));
        }

        [Fact]
        public async Task GetByPaymentReference_returns_a_withdrawn_entitlement_too()
        {
            var buyer = await SeedAsync(withEntitlement: true, withdrawnAtUtc: DateTime.UtcNow.AddDays(-1));

            var found = await RepositoryCallAsync(r => r.GetByPaymentReference(buyer.PaymentReference));

            Assert.NotNull(found);
            Assert.NotNull(found!.WithdrawnAtUtc);
        }

        // ---------- harness ----------

        private sealed record Buyer(string UserId, string CustomerId, string PaymentReference, Guid? EntitlementId);

        private async Task<Buyer> SeedAsync(bool withEntitlement, DateTime? withdrawnAtUtc = null, DateTime? accessFromUtc = null)
        {
            var suffix = Guid.NewGuid().ToString("N");
            var customerId = "cus_refund_" + suffix;
            var paymentReference = "pi_refund_" + suffix;

            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var email = $"refund-{suffix}@test.local";
            var user = new MyHubUser
            {
                UserName = email,
                Email = email,
                StripeCustomerId = customerId,
                SubscriptionStartDateUTC = SubscriptionStart,
                SubscriptionEndDateUTC = DateTime.UtcNow.Date.AddDays(20),
            };
            Assert.True((await users.CreateAsync(user, "Refund!2026")).Succeeded);

            Guid? entitlementId = null;
            if (withEntitlement)
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var row = new Entitlement
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    TargetType = ContentTargetType.Collection,
                    TargetId = Guid.NewGuid(),
                    StripePriceId = "price_refund_" + suffix,
                    PaymentReference = paymentReference,
                    GrantedAtUtc = DateTime.UtcNow.AddDays(-1),
                    AccessFromUtc = accessFromUtc ?? DateTime.UtcNow.AddDays(-1),
                    WithdrawnAtUtc = withdrawnAtUtc,
                };
                db.Entitlements.Add(row);
                await db.SaveChangesAsync();
                entitlementId = row.Id;
            }
            return new Buyer(user.Id, customerId, paymentReference, entitlementId);
        }

        private static PaymentWebhookEvent Refund(Buyer buyer, bool full) => new()
        {
            Type = PaymentEventType.PaymentRefunded,
            RawType = "charge.refunded",
            EventId = "evt_refund_" + Guid.NewGuid().ToString("N"),
            CustomerId = buyer.CustomerId,
            Currency = "pln",
            PaymentReference = buyer.PaymentReference,
            AmountTotal = Amount,
            AmountRefunded = full ? Amount : 1000,
            Refunded = full,
        };

        private Task DeliverAsync(PaymentWebhookEvent evt)
        {
            var overrides = new Dictionary<Type, Func<IServiceProvider, object>>
            {
                [typeof(IPaymentProvider)] = _ => new StripeWebhookAtomicityTests.CannedEventPaymentProvider(evt),
            };
            var receiver = new StripeMessageReceiver(
                _app.Services.GetRequiredService<IBackgroundJobClient>(),
                new StripeWebhookAtomicityTests.OverridingScopeFactory(_app.Services.GetRequiredService<IServiceScopeFactory>(), overrides),
                new ConfigurationBuilder().Build(),
                new Logger<StripeMessageReceiver>(new LoggerFactory(new[] { _logs })));
            return receiver.ProcessReconciledEventAsync(
                new PaymentEventEnvelope { EventId = evt.EventId!, RawType = evt.RawType!, PayloadJson = "{}" });
        }

        private async Task<WithdrawalResult> WithdrawAsync(Buyer buyer, Func<Task> onRefund)
        {
            using var scope = _app.NewScope();
            var service = new WithdrawalService(
                scope.ServiceProvider.GetRequiredService<IEntitlementRepository>(),
                scope.ServiceProvider.GetRequiredService<ISettingsService>(),
                new RefundingCheckout(buyer.PaymentReference, onRefund),
                new Logger<WithdrawalService>(new LoggerFactory(new[] { _logs })));
            return await service.WithdrawFromPurchase(buyer.UserId, buyer.EntitlementId!.Value);
        }

        private IEnumerable<CapturingLoggerProvider.Entry> ReceiverLogs()
            => _logs.Entries.Where(e => e.Category == typeof(StripeMessageReceiver).FullName);

        private async Task<T> RepositoryCallAsync<T>(Func<IEntitlementRepository, Task<T>> call)
        {
            using var scope = _app.NewScope();
            return await call(scope.ServiceProvider.GetRequiredService<IEntitlementRepository>());
        }

        private async Task<Entitlement> EntitlementAsync(Guid id)
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Entitlements.AsNoTracking().SingleAsync(e => e.Id == id);
        }

        private async Task<int> WithdrawnCountAsync(string userId)
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Entitlements.AsNoTracking()
                .CountAsync(e => e.UserId == userId && e.WithdrawnAtUtc != null);
        }

        private async Task<(DateTime Start, DateTime End)> DatesAsync(string userId)
        {
            using var scope = _app.NewScope();
            var user = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            return (user.SubscriptionStartDateUTC, user.SubscriptionEndDateUTC);
        }

        /// <summary>Accepts the refund of the expected payment only, after running <c>onRefund</c>.</summary>
        private sealed class RefundingCheckout : ICheckoutService
        {
            private readonly string _expectedReference;
            private readonly Func<Task> _onRefund;

            public RefundingCheckout(string expectedReference, Func<Task> onRefund)
            {
                _expectedReference = expectedReference;
                _onRefund = onRefund;
            }

            public async Task<bool> RefundPayment(string paymentReference)
            {
                if (paymentReference != _expectedReference) return false;
                await _onRefund();
                return true;
            }

            public bool PaymentsEnabled => true;
            public Task<bool> HasUserActiveSubscription(string customerId) => throw new NotSupportedException();
            public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => throw new NotSupportedException();
            public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) => throw new NotSupportedException();
            public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false) => throw new NotSupportedException();
            public Task<bool> IsSessionPaymentPaid(string sessionId) => throw new NotSupportedException();
            public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotSupportedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotSupportedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotSupportedException();
            public Task<bool> RefundCanceledOrder(string userId) => throw new NotSupportedException();
            public Task<bool> CancelSubscription(string userId) => throw new NotSupportedException();
        }
    }
}
