using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// A cooling-off order whose Stripe customer matches no user (KAN-262), on a REAL PostgreSQL with the real
    /// user lookup and idempotency gate: rejected on every delivery, never recorded as processed, nothing scheduled.
    /// </summary>
    [Collection("app")]
    public class CoolingOffUnknownBuyerTests
    {
        private readonly AppFixture _app;
        private readonly RecordingJobs _jobs = new();

        public CoolingOffUnknownBuyerTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Every_delivery_is_rejected_and_the_event_is_never_recorded_as_processed()
        {
            var evt = Order("cus_unknown_" + Guid.NewGuid().ToString("N"));

            await AssertRejectedAsync(evt);
            await AssertRejectedAsync(evt);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task An_order_without_a_customer_id_is_not_attributed_to_a_user_who_has_no_stripe_customer(string? customerId)
        {
            var email = $"nocustomer-{Guid.NewGuid():N}@test.local";
            var user = new MyHubUser { UserName = email, Email = email, StripeCustomerId = customerId! };
            using (var scope = _app.NewScope())
                Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>().CreateAsync(user, "NoCustomer!2026")).Succeeded);

            await AssertRejectedAsync(Order(customerId));

            using var check = _app.NewScope();
            var stored = await check.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Null(stored.HangfireJobId);
            Assert.True(stored.SubscriptionEndDateUTC < DateTime.UtcNow);
        }

        private static PaymentWebhookEvent Order(string? customerId) => new()
        {
            Type = PaymentEventType.CheckoutCompleted,
            RawType = "checkout.session.completed",
            EventId = "evt_coolingoff_" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId!,
            Currency = "pln",
            SessionMode = "payment",
            AmountTotal = 4900,
            PaymentReference = "pi_coolingoff_" + Guid.NewGuid().ToString("N"),
            // Maps to no content price, which is what makes it a cooling-off subscription order.
            LineItemPriceId = "price_coolingoff_" + Guid.NewGuid().ToString("N"),
        };

        private async Task AssertRejectedAsync(PaymentWebhookEvent evt)
        {
            // The canned provider throws NotSupportedException from every Stripe call, so a call made before
            // the rejection would surface as the wrong exception type here.
            var overrides = new Dictionary<Type, Func<IServiceProvider, object>>
            {
                [typeof(IPaymentProvider)] = _ => new StripeWebhookAtomicityTests.CannedEventPaymentProvider(evt),
            };
            var receiver = new StripeMessageReceiver(
                _jobs,
                new StripeWebhookAtomicityTests.OverridingScopeFactory(_app.Services.GetRequiredService<IServiceScopeFactory>(), overrides),
                new ConfigurationBuilder().Build(),
                NullLogger<StripeMessageReceiver>.Instance);

            await Assert.ThrowsAsync<UnprocessableBillingEventException>(() => receiver.ProcessReconciledEventAsync(
                new PaymentEventEnvelope { EventId = evt.EventId!, RawType = evt.RawType!, PayloadJson = "{}" }));

            Assert.Empty(_jobs.Created);
            using var scope = _app.NewScope();
            Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProcessedStripeEvents.AsNoTracking()
                .AnyAsync(e => e.StripeEventId == evt.EventId));
        }

        private sealed class RecordingJobs : IBackgroundJobClient
        {
            public List<Job> Created { get; } = new();
            public string Create(Job job, IState state)
            {
                Created.Add(job);
                return $"job-{Created.Count}";
            }
            public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotSupportedException();
        }
    }
}
