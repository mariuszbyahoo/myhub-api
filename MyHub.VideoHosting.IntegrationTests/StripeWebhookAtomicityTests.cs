using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-203 on a REAL PostgreSQL: the webhook consumer's claim -> business write -> mark-processed is ONE
    /// transaction. A failure injected right AFTER the business write must commit nothing (no grant, no claim),
    /// and the redelivery must then apply the event exactly once. The in-memory provider the unit suite uses
    /// has no transactions, so only this suite can prove it.
    ///
    /// <para>
    /// The consumer runs against the booted app's real DI (Npgsql context with the retrying execution
    /// strategy, real repositories, real idempotency gate). Only the payment provider (a canned parsed event)
    /// and the entitlement repository (a decorator that throws after the real write) are swapped in.
    /// </para>
    /// </summary>
    [Collection("app")]
    public class StripeWebhookAtomicityTests
    {
        private readonly AppFixture _app;

        public StripeWebhookAtomicityTests(AppFixture app) => _app = app;

        [Fact]
        public async Task A_failure_after_the_business_write_commits_nothing_and_the_redelivery_applies_it_once()
        {
            var (userId, evt, targetId) = await SeedOneTimePurchaseAsync();
            var injector = new FailureInjector { FailNextWrite = true };
            var receiver = CreateReceiver(evt, injector);
            var envelope = new PaymentEventEnvelope { EventId = evt.EventId!, RawType = evt.RawType!, PayloadJson = "{}" };

            // 1st delivery: the entitlement INSERT succeeds, then the injected failure fires before MarkProcessed.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.ProcessReconciledEventAsync(envelope));
            Assert.Equal(FailureInjector.Message, ex.Message);
            Assert.Equal(1, injector.WritesAttempted);

            // Nothing committed: neither the grant nor the claim.
            Assert.Equal(0, await CountEntitlementsAsync(userId, targetId));
            Assert.Equal(0, await CountClaimsAsync(evt.EventId!));

            // Redelivery: processed exactly once and recorded as processed.
            await receiver.ProcessReconciledEventAsync(envelope);
            Assert.Equal(1, await CountEntitlementsAsync(userId, targetId));
            Assert.True(await IsProcessedAsync(evt.EventId!));

            // A further duplicate is acked by the gate without touching the business path again.
            await receiver.ProcessReconciledEventAsync(envelope);
            Assert.Equal(1, await CountEntitlementsAsync(userId, targetId));
            Assert.Equal(2, injector.WritesAttempted);
            Assert.Equal(1, await CountClaimsAsync(evt.EventId!));
        }

        [Fact]
        public async Task Concurrent_deliveries_wait_for_the_winner_and_apply_the_event_exactly_once()
        {
            // Inside the transaction the claim INSERT holds the key until commit, so the losing deliveries block on
            // their own INSERT and then see a PROCESSED row — they ack as duplicates instead of failing "in flight".
            var (userId, evt, targetId) = await SeedOneTimePurchaseAsync();
            var injector = new FailureInjector();
            var receiver = CreateReceiver(evt, injector);
            var envelope = new PaymentEventEnvelope { EventId = evt.EventId!, RawType = evt.RawType!, PayloadJson = "{}" };

            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => receiver.ProcessReconciledEventAsync(envelope))));

            Assert.Equal(1, injector.WritesAttempted);
            Assert.Equal(1, await CountEntitlementsAsync(userId, targetId));
            Assert.True(await IsProcessedAsync(evt.EventId!));
        }

        private StripeMessageReceiver CreateReceiver(PaymentWebhookEvent evt, FailureInjector injector)
        {
            var overrides = new Dictionary<Type, Func<IServiceProvider, object>>
            {
                [typeof(IPaymentProvider)] = _ => new CannedEventPaymentProvider(evt),
                [typeof(IEntitlementRepository)] = sp => new FailAfterWriteEntitlementRepository(
                    ActivatorUtilities.CreateInstance<DAL.Repositories.EntitlementRepository>(sp), injector),
            };
            return new StripeMessageReceiver(
                _app.Services.GetRequiredService<IBackgroundJobClient>(),
                new OverridingScopeFactory(_app.Services.GetRequiredService<IServiceScopeFactory>(), overrides),
                new ConfigurationBuilder().Build(),
                NullLogger<StripeMessageReceiver>.Instance);
        }

        private async Task<(string UserId, PaymentWebhookEvent Evt, Guid TargetId)> SeedOneTimePurchaseAsync()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var customerId = "cus_atomic_" + suffix;
            var priceId = "price_atomic_" + suffix;
            var targetId = Guid.NewGuid();

            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var email = $"atomic-{suffix}@test.local";
            var user = new MyHubUser { UserName = email, Email = email, StripeCustomerId = customerId };
            Assert.True((await users.CreateAsync(user, "Atomic!2026")).Succeeded);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ContentPrices.Add(new ContentPrice
            {
                Id = Guid.NewGuid(),
                StripePriceId = priceId,
                TargetType = ContentTargetType.Collection,
                TargetId = targetId,
                Active = true,
                UnitAmount = 4900,
                Currency = "pln"
            });
            await db.SaveChangesAsync();

            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                EventId = "evt_atomic_" + suffix,
                CustomerId = customerId,
                Currency = "pln",
                SessionMode = "payment",
                AmountTotal = 4900,
                PaymentReference = "pi_atomic_" + suffix,
                LineItemPriceId = priceId,
            };
            return (user.Id.ToLowerInvariant(), evt, targetId);
        }

        private async Task<int> CountEntitlementsAsync(string userId, Guid targetId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Entitlements.AsNoTracking().CountAsync(e => e.UserId == userId && e.TargetId == targetId);
        }

        private async Task<int> CountClaimsAsync(string eventId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.ProcessedStripeEvents.AsNoTracking().CountAsync(e => e.StripeEventId == eventId);
        }

        private async Task<bool> IsProcessedAsync(string eventId)
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().IsProcessedAsync(eventId);
        }

        private sealed class FailureInjector
        {
            public const string Message = "injected failure after the business write";
            private int _writesAttempted;
            public volatile bool FailNextWrite;
            public int WritesAttempted => Volatile.Read(ref _writesAttempted);
            public void OnWritten()
            {
                Interlocked.Increment(ref _writesAttempted);
                if (FailNextWrite)
                {
                    FailNextWrite = false;
                    throw new InvalidOperationException(Message);
                }
            }
        }

        /// <summary>The real repository; the injected failure fires only after its INSERT was saved.</summary>
        private sealed class FailAfterWriteEntitlementRepository : IEntitlementRepository
        {
            private readonly IEntitlementRepository _inner;
            private readonly FailureInjector _injector;

            public FailAfterWriteEntitlementRepository(IEntitlementRepository inner, FailureInjector injector)
            {
                _inner = inner;
                _injector = injector;
            }

            public async Task<Guid> AddEntitlement(string userId, ContentTargetType targetType, Guid targetId, string stripePriceId,
                string paymentReference, DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null)
            {
                var id = await _inner.AddEntitlement(userId, targetType, targetId, stripePriceId, paymentReference, accessFromUtc, consentRecordedUtc, waiverVersion);
                _injector.OnWritten();
                return id;
            }

            public Task<bool> HasVideoEntitlement(string userId, Guid videoId) => _inner.HasVideoEntitlement(userId, videoId);
            public Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId) => _inner.GetUserEntitlements(userId);
            public Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds) => _inner.GetOwnedVideoIds(userId, videoIds);
            public Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId) => _inner.GetOwnedEntitlement(entitlementId, userId);
            public Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc) => _inner.MarkWithdrawn(entitlementId, withdrawnAtUtc);
            public Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference) => _inner.GetByPaymentReference(paymentReference);
        }

        /// <summary>Hands the consumer an already-parsed event; no Stripe call is ever made.</summary>
        internal sealed class CannedEventPaymentProvider : IPaymentProvider
        {
            private readonly PaymentWebhookEvent _evt;
            public CannedEventPaymentProvider(PaymentWebhookEvent evt) => _evt = evt;

            public PaymentMode Mode => PaymentMode.Standalone;
            public bool IsEnabled => true;
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => _evt;
            public bool EventBelongsToThisDeploy(string? eventAccountId) => true;

            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null) => throw new NotSupportedException();
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false) => throw new NotSupportedException();
            public Task<bool> HasActiveSubscriptionAsync(string customerId) => throw new NotSupportedException();
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => throw new NotSupportedException();
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) => throw new NotSupportedException();
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => throw new NotSupportedException();
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) => throw new NotSupportedException();
            public Task<bool> RefundLatestPaymentAsync(string customerId) => throw new NotSupportedException();
            public Task<bool> RefundPaymentAsync(string paymentReference) => throw new NotSupportedException();
            public Task<bool> CancelSubscriptionsAsync(string customerId) => throw new NotSupportedException();
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId) => throw new NotSupportedException();
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => throw new NotSupportedException();
            public Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, CancellationToken ct = default) => throw new NotSupportedException();
        }

        /// <summary>
        /// Scopes from the booted app, with a few services replaced. One instance per override per scope, built
        /// from that scope's provider, so a decorated repository shares the scope's DbContext like the real one.
        /// </summary>
        internal sealed class OverridingScopeFactory : IServiceScopeFactory
        {
            private readonly IServiceScopeFactory _inner;
            private readonly IReadOnlyDictionary<Type, Func<IServiceProvider, object>> _overrides;

            public OverridingScopeFactory(IServiceScopeFactory inner, IReadOnlyDictionary<Type, Func<IServiceProvider, object>> overrides)
            {
                _inner = inner;
                _overrides = overrides;
            }

            public IServiceScope CreateScope() => new Scope(_inner.CreateScope(), _overrides);

            private sealed class Scope : IServiceScope, IServiceProvider
            {
                private readonly IServiceScope _inner;
                private readonly IReadOnlyDictionary<Type, Func<IServiceProvider, object>> _overrides;
                private readonly Dictionary<Type, object> _built = new();

                public Scope(IServiceScope inner, IReadOnlyDictionary<Type, Func<IServiceProvider, object>> overrides)
                {
                    _inner = inner;
                    _overrides = overrides;
                }

                public IServiceProvider ServiceProvider => this;

                public object? GetService(Type serviceType)
                {
                    if (!_overrides.TryGetValue(serviceType, out var factory))
                        return _inner.ServiceProvider.GetService(serviceType);
                    lock (_built)
                    {
                        if (!_built.TryGetValue(serviceType, out var instance))
                            _built[serviceType] = instance = factory(_inner.ServiceProvider);
                        return instance;
                    }
                }

                public void Dispose() => _inner.Dispose();
            }
        }
    }
}
