using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Verifies that billing-critical, unprocessable webhook events FAIL LOUD — the consumer throws
    /// UnprocessableBillingEventException, which escapes Consume (past its catch-and-log) so MassTransit
    /// faults the message to the dead-letter queue, instead of silently producing a wrong billing
    /// outcome (an unwanted subscription, or a dropped entitlement).
    /// Also covers the ack policy around it: an unexpected/transient failure must fault too (so the
    /// message is redelivered rather than acked-and-lost), while a redelivery of an already-applied
    /// event must ack cleanly without granting twice.
    /// </summary>
    public class StripeWebhookFailLoudTests
    {
        // Drives the consumer through the MassTransit test harness with the given crafted event and
        // fakes, and returns whether it faulted with TException.
        private static async Task<bool> ConsumeFaultsWith<TException>(PaymentWebhookEvent evt, MyHubUserDto? buyer, ContentPriceInfo? contentPrice,
            SubscriptionPeriod? subscriptionPeriod = null, Exception? usersRepoFailure = null, IList<PriceDto>? planPrices = null,
            IReadOnlyList<EntitlementInfo>? ownedEntitlements = null) where TException : Exception
            => await Consume(evt, buyer, contentPrice, subscriptionPeriod, usersRepoFailure, planPrices, ownedEntitlements,
                fault => fault is TException);

        // Drives a SUCCESSFUL one-time grant through the consumer under the given cooling-off settings and
        // returns what was actually written to the entitlement repository — the wiring the pure
        // CoolingOffPolicy tests cannot see (settings -> policy -> repository, plus waiver evidence).
        private static async Task<FakeEntitlementRepository.Grant> ConsumeAndCaptureGrant(
            PaymentWebhookEvent evt, MyHubUserDto buyer, ContentPriceInfo contentPrice, MyHubSettingsModel settings)
        {
            var entitlements = new FakeEntitlementRepository(null, allowGrants: true);
            var consumed = await Consume(evt, buyer, contentPrice, null, null, null, null,
                fault => fault == null, settings, entitlements);
            Assert.True(consumed, "the consumer did not ack the event cleanly");
            Assert.NotNull(entitlements.LastGrant);
            return entitlements.LastGrant!;
        }

        private static Task<bool> ConsumeFaultsWithBillingException(PaymentWebhookEvent evt, MyHubUserDto? buyer, ContentPriceInfo? contentPrice, SubscriptionPeriod? subscriptionPeriod = null)
            => ConsumeFaultsWith<UnprocessableBillingEventException>(evt, buyer, contentPrice, subscriptionPeriod);

        // Same drive-through, asserting the message was consumed with NO fault at all (a clean ack).
        private static Task<bool> ConsumeAcksCleanly(PaymentWebhookEvent evt, MyHubUserDto? buyer, ContentPriceInfo? contentPrice,
            IReadOnlyList<EntitlementInfo>? ownedEntitlements = null)
            => Consume(evt, buyer, contentPrice, null, null, null, ownedEntitlements, fault => fault == null);

        private static async Task<bool> Consume(PaymentWebhookEvent evt, MyHubUserDto? buyer, ContentPriceInfo? contentPrice,
            SubscriptionPeriod? subscriptionPeriod, Exception? usersRepoFailure, IList<PriceDto>? planPrices,
            IReadOnlyList<EntitlementInfo>? ownedEntitlements, Func<Exception?, bool> faultMatches,
            MyHubSettingsModel? settings = null, FakeEntitlementRepository? entitlementRepo = null,
            FakeBackgroundJobClient? jobs = null, FakeUsersRepository? usersRepo = null, FakePaymentProvider? payments = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IBackgroundJobClient>(jobs ?? new FakeBackgroundJobClient());
            services.AddScoped<IPaymentProvider>(_ => payments ?? new FakePaymentProvider(evt, subscriptionPeriod));
            services.AddScoped<IUsersRepository>(_ => usersRepo ?? new FakeUsersRepository(buyer, usersRepoFailure));
            // Only captured into the scheduled job's expression, never invoked here.
            services.AddScoped<ICheckoutService>(_ => new StubCheckoutService(true));
            services.AddScoped<ISubscriptionPlanService>(_ => new FakeSubscriptionPlanService());
            services.AddScoped<IContentPriceRepository>(_ => new FakeContentPriceRepository(contentPrice));
            services.AddScoped<IEntitlementRepository>(_ => entitlementRepo ?? new FakeEntitlementRepository(ownedEntitlements));
            // The consumer reads the cooling-off mode/window from the settings singleton; default the
            // fake to the shipped defaults (None / 14 days). Every test that actually exercises a
            // cooling-off mode passes its own settings explicitly.
            services.AddScoped<ISettingsService>(_ => new FakeSettingsService(settings ?? new MyHubSettingsModel()));
            services.AddScoped<IStripeProductsService>(_ => new FakeStripeProductsService(planPrices));
            services.AddMassTransitTestHarness(x => x.AddConsumer<StripeMessageReceiver>());

            var provider = services.BuildServiceProvider();
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                await harness.Bus.Publish(new StripeEventDTO { StripeSignature = "sig", JsonRequestBody = "{}" });
                // True only if the message was consumed AND its outcome matches the expectation.
                return await harness.Consumed.Any<StripeEventDTO>(x => faultMatches(x.Exception));
            }
            finally
            {
                await harness.Stop();
            }
        }

        [Fact]
        public async Task Null_line_item_price_on_paid_session_fails_loud()
        {
            // mode=payment but the line-item price id could not be resolved (fetch failed) -> we must
            // NOT guess (would risk creating an unwanted subscription).
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                AccountId = "acct_test",
                SessionMode = "payment",
                CustomerId = "cus_test",
                LineItemPriceId = null,
                PaymentReference = "pi_test",
            };
            Assert.True(await ConsumeFaultsWithBillingException(evt, buyer: null, contentPrice: null));
        }

        [Fact]
        public async Task One_time_purchase_with_no_matching_user_fails_loud()
        {
            // The price maps to a ContentPrice (one-time), but the Stripe customer has no MyHubUser ->
            // granting is impossible; must fail loud (paid-no-access), not silently drop.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                AccountId = "acct_test",
                SessionMode = "payment",
                CustomerId = "cus_missing",
                LineItemPriceId = "price_onetime",
                PaymentReference = "pi_test",
            };
            var contentPrice = new ContentPriceInfo
            {
                Id = Guid.NewGuid(),
                StripePriceId = "price_onetime",
                TargetType = ContentTargetType.Video,
                TargetId = Guid.NewGuid(),
                Active = true,
            };
            Assert.True(await ConsumeFaultsWithBillingException(evt, buyer: null, contentPrice: contentPrice));
        }

        [Fact]
        public async Task Subscription_renewal_with_unresolvable_period_fails_loud()
        {
            // invoice.payment_succeeded but no subscription id and no invoice-line period (the dahlia
            // regression). Previously evt.PeriodEnd.Value threw into the generic catch and the grant
            // silently vanished (customer stuck on -infinity). Must dead-letter instead.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.SubscriptionRenewed,
                RawType = "invoice.payment_succeeded",
                AccountId = "acct_test",
                CustomerId = "cus_test",
                SubscriptionId = null,
                PeriodStart = null,
                PeriodEnd = null,
            };
            Assert.True(await ConsumeFaultsWithBillingException(evt, buyer: null, contentPrice: null, subscriptionPeriod: null));
        }

        [Fact]
        public async Task Subscription_renewal_with_resolved_period_but_no_matching_user_fails_loud()
        {
            // Period resolves fine from the subscription, but the Stripe customer has no MyHubUser ->
            // paid-no-access; must fail loud rather than drop the grant.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.SubscriptionRenewed,
                RawType = "invoice.payment_succeeded",
                AccountId = "acct_test",
                CustomerId = "cus_missing",
                SubscriptionId = "sub_test",
            };
            var period = new SubscriptionPeriod
            {
                SubscriptionId = "sub_test",
                CurrentPeriodStart = DateTime.UtcNow.AddDays(-1),
                CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
            };
            Assert.True(await ConsumeFaultsWithBillingException(evt, buyer: null, contentPrice: null, subscriptionPeriod: period));
        }

        [Fact]
        public async Task Unexpected_transient_failure_is_not_swallowed()
        {
            // A plain infrastructure blip (DB down, timeout) mid-processing. The generic catch used to
            // log-and-return, which ACKED the message: the renewal was never redelivered and the
            // customer stayed paid-but-no-access. It must now escape so MassTransit retries it.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.SubscriptionRenewed,
                RawType = "invoice.payment_succeeded",
                AccountId = "acct_test",
                CustomerId = "cus_test",
                SubscriptionId = "sub_test",
            };
            var period = new SubscriptionPeriod
            {
                SubscriptionId = "sub_test",
                CurrentPeriodStart = DateTime.UtcNow.AddDays(-1),
                CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
            };
            // Not an UnprocessableBillingEventException — a transient one, classified as retryable.
            Assert.True(await ConsumeFaultsWith<TimeoutException>(evt, buyer: null, contentPrice: null,
                subscriptionPeriod: period, usersRepoFailure: new TimeoutException("transient database failure")));
        }

        [Fact]
        public async Task Cooling_off_checkout_with_no_matching_plan_price_fails_loud()
        {
            // The paid amount/currency matches no recurring price on the plan (price edited or removed
            // mid-checkout). desiredPrice was dereferenced unguarded here — an NRE that the generic catch
            // then swallowed. It must be an explicit, logged rejection instead.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                AccountId = "acct_test",
                SessionMode = "payment",
                CustomerId = "cus_test",
                LineItemPriceId = "price_coolingoff",
                PaymentReference = "pi_test",
                Currency = "pln",
                AmountTotal = 4900,
            };
            // Only a differently-priced plan price exists -> no match.
            var prices = new List<PriceDto> { new PriceDto("price_other", true, "prod_test", "pln", 9900, "month") };
            // A known buyer, and the message checked: an unknown buyer is rejected earlier with the same type.
            Assert.True(await Consume(evt, CoolingOffBuyer(), null, null, null, prices, null,
                fault => fault is UnprocessableBillingEventException && fault.Message.Contains("no matching recurring price")));
        }

        [Fact]
        public async Task Redelivered_one_time_purchase_acks_without_granting_twice()
        {
            // Idempotency: the buyer already holds a lifetime entitlement for this target (an earlier
            // delivery of the same event applied it). The consumer must ack cleanly — FakeEntitlementRepository
            // throws from AddEntitlement, so a second grant would surface as a fault here.
            var targetId = Guid.NewGuid();
            var buyer = new MyHubUserDto(Guid.NewGuid(), "buyer@example.test", "User", true, "cus_test", DateTime.UtcNow.AddYears(-1), DateTime.UtcNow.AddYears(-1), null);
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                AccountId = "acct_test",
                SessionMode = "payment",
                CustomerId = "cus_test",
                LineItemPriceId = "price_onetime",
                PaymentReference = "pi_test",
            };
            var contentPrice = new ContentPriceInfo
            {
                Id = Guid.NewGuid(),
                StripePriceId = "price_onetime",
                TargetType = ContentTargetType.Video,
                TargetId = targetId,
                Active = true,
            };
            var owned = new List<EntitlementInfo>
            {
                new EntitlementInfo { Id = Guid.NewGuid(), TargetType = ContentTargetType.Video, TargetId = targetId, StripePriceId = "price_onetime", GrantedAtUtc = DateTime.UtcNow.AddMinutes(-5) }
            };
            Assert.True(await ConsumeAcksCleanly(evt, buyer, contentPrice, ownedEntitlements: owned));
        }

        [Fact]
        public async Task Cooling_off_month_order_schedules_a_trial_ending_exactly_at_the_granted_end_date()
        {
            // KAN-175 Finding 2 / KAN-185: a month price used to schedule the deferred subscription with a
            // NEGATIVE trial (~ -31 days), so Stripe got a trial_end in the past and no subscription was made.
            // The job now carries an absolute trial end equal to the end date written for the buyer.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.CheckoutCompleted,
                RawType = "checkout.session.completed",
                AccountId = "acct_test",
                SessionMode = "payment",
                CustomerId = "cus_test",
                LineItemPriceId = "price_coolingoff",
                PaymentReference = "pi_test",
                Currency = "pln",
                AmountTotal = 4900,
                Metadata = new Dictionary<string, string> { [InvoiceLanguage.MetadataKey] = "pl" },
            };
            var prices = new List<PriceDto> { new PriceDto("price_month", true, "prod_test", "pln", 4900, "month") };
            var jobs = new FakeBackgroundJobClient(captureJobs: true);
            var users = new FakeUsersRepository(CoolingOffBuyer(), recordWrites: true);
            var payments = new FakePaymentProvider(evt);
            var settings = new MyHubSettingsModel { CoolingOffDays = 14 };

            var before = DateTime.UtcNow;
            var consumed = await Consume(evt, null, null, null, null, prices, null, fault => fault == null,
                settings, null, jobs, users, payments);
            Assert.True(consumed, "the consumer did not ack the event cleanly");

            Assert.Equal(1, payments.DefaultPaymentMethodCalls);
            var job = Assert.Single(jobs.Created);
            Assert.Equal(nameof(ICheckoutService.CreateDeferredSubscriptionUntil), job.Method.Name);
            Assert.Equal("cus_test", job.Args[0]);
            Assert.Equal("price_month", job.Args[1]);
            var trialEnd = Assert.IsType<DateTime>(job.Args[2]);

            Assert.NotNull(users.LastDates);
            Assert.Equal(users.LastDates!.Value.End, trialEnd);
            Assert.True(trialEnd > before, "trial end must be in the future");
            Assert.Equal("pl", job.Args[3]);
            var expected = DeferredSubscriptionSchedule.For("month", before, 14);
            Assert.True(trialEnd == expected.EndUtc || trialEnd == expected.EndUtc.AddDays(1), "tolerate a midnight rollover during the test");
        }

        // ── cooling-off subscription order from a buyer this instance does not know (KAN-262) ──────

        private static PaymentWebhookEvent CoolingOffOrder(string? customerId) => new PaymentWebhookEvent
        {
            Type = PaymentEventType.CheckoutCompleted,
            RawType = "checkout.session.completed",
            AccountId = "acct_test",
            SessionMode = "payment",
            CustomerId = customerId,
            LineItemPriceId = "price_coolingoff",
            PaymentReference = "pi_test",
            Currency = "pln",
            AmountTotal = 4900,
        };

        // Delivers an order that would be applied in full for a known buyer (matching plan price, fakes that
        // accept every write), so only the unknown-buyer check can keep the recorded effects empty.
        private static async Task<(List<Exception?> Faults, FakeBackgroundJobClient Jobs, FakeUsersRepository Users, FakePaymentProvider Payments)>
            DeliverCoolingOffOrder(string? customerId, MyHubUserDto? userFound, int deliveries = 1)
        {
            var evt = CoolingOffOrder(customerId);
            var prices = new List<PriceDto> { new PriceDto("price_month", true, "prod_test", "pln", 4900, "month") };
            var jobs = new FakeBackgroundJobClient(captureJobs: true);
            var users = new FakeUsersRepository(userFound, recordWrites: true);
            var payments = new FakePaymentProvider(evt);
            var faults = new List<Exception?>();
            for (var i = 0; i < deliveries; i++)
                await Consume(evt, null, null, null, null, prices, null, fault => { faults.Add(fault); return true; },
                    null, null, jobs, users, payments);
            return (faults, jobs, users, payments);
        }

        [Fact]
        public async Task Cooling_off_order_from_an_unknown_buyer_fails_loud()
        {
            var result = await DeliverCoolingOffOrder("cus_other_instance", userFound: null);

            var fault = Assert.IsType<UnprocessableBillingEventException>(Assert.Single(result.Faults));
            Assert.Contains("cus_other_instance", fault.Message);
            Assert.Contains("no matching user", fault.Message);
        }

        [Fact]
        public async Task Cooling_off_order_from_an_unknown_buyer_schedules_no_job_and_touches_nothing()
        {
            var result = await DeliverCoolingOffOrder("cus_other_instance", userFound: null);

            Assert.Empty(result.Jobs.Created);
            Assert.Equal(0, result.Payments.DefaultPaymentMethodCalls);
            Assert.Null(result.Users.LastDates);
        }

        [Fact]
        public async Task Redelivered_cooling_off_order_from_an_unknown_buyer_is_rejected_again_and_schedules_nothing()
        {
            var result = await DeliverCoolingOffOrder("cus_other_instance", userFound: null, deliveries: 2);

            Assert.Equal(2, result.Faults.Count);
            Assert.All(result.Faults, fault => Assert.IsType<UnprocessableBillingEventException>(fault));
            Assert.Empty(result.Jobs.Created);
            Assert.Equal(0, result.Payments.DefaultPaymentMethodCalls);
            Assert.Null(result.Users.LastDates);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task Cooling_off_order_without_a_customer_id_is_rejected_even_if_a_lookup_would_match_someone(string? customerId)
        {
            // The database lookup matches a null id to any user without a Stripe customer.
            var result = await DeliverCoolingOffOrder(customerId, userFound: CoolingOffBuyer());

            Assert.IsType<UnprocessableBillingEventException>(Assert.Single(result.Faults));
            Assert.Empty(result.Jobs.Created);
            Assert.Equal(0, result.Payments.DefaultPaymentMethodCalls);
            Assert.Null(result.Users.LastDates);
        }

        // ── cooling-off: the webhook applies the CONFIGURED mode to the grant it writes ───────────

        private static readonly Guid CoolingOffTargetId = Guid.Parse("ee000000-0000-0000-0000-000000000001");

        private static MyHubUserDto CoolingOffBuyer() =>
            new MyHubUserDto(Guid.NewGuid(), "buyer@example.test", "User", true, "cus_test", DateTime.UtcNow.AddYears(-1), DateTime.UtcNow.AddYears(-1), null);

        private static ContentPriceInfo CoolingOffPrice() => new ContentPriceInfo
        {
            Id = Guid.NewGuid(),
            StripePriceId = "price_onetime",
            TargetType = ContentTargetType.Video,
            TargetId = CoolingOffTargetId,
            Active = true,
        };

        private static PaymentWebhookEvent CoolingOffEvent(IReadOnlyDictionary<string, string>? metadata = null) => new PaymentWebhookEvent
        {
            Type = PaymentEventType.CheckoutCompleted,
            RawType = "checkout.session.completed",
            AccountId = "acct_test",
            SessionMode = "payment",
            CustomerId = "cus_test",
            LineItemPriceId = "price_onetime",
            PaymentReference = "pi_test",
            Metadata = metadata ?? new Dictionary<string, string>(),
        };

        [Fact]
        public async Task DelayedAccess_grant_is_written_with_access_starting_after_the_configured_window()
        {
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.DelayedAccess, CoolingOffDays = 14 };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(), CoolingOffBuyer(), CoolingOffPrice(), settings);

            // The whole point: the row exists from the moment of payment but does not open the content
            // until the window closes.
            Assert.InRange(grant.AccessFromUtc, before.AddDays(14), DateTime.UtcNow.AddDays(14));
            Assert.Null(grant.ConsentRecordedUtc);  // no waiver in this mode
            Assert.Null(grant.WaiverVersion);
        }

        [Fact]
        public async Task None_mode_grants_immediate_access()
        {
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.None, CoolingOffDays = 14 };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(), CoolingOffBuyer(), CoolingOffPrice(), settings);

            // No statutory window at all — the configured days must NOT leak in as a delay.
            Assert.InRange(grant.AccessFromUtc, before, DateTime.UtcNow);
            Assert.Null(grant.ConsentRecordedUtc);
        }

        [Fact]
        public async Task ImmediateWithWaiver_records_the_consent_evidence_the_SPA_sent()
        {
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.ImmediateWithWaiver, CoolingOffDays = 14 };
            var metadata = new Dictionary<string, string>
            {
                [CoolingOffPolicy.WaiverConsentMetadataKey] = "true",
                [CoolingOffPolicy.WaiverVersionMetadataKey] = "v1",
            };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(metadata), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.InRange(grant.AccessFromUtc, before, DateTime.UtcNow);   // immediate delivery
            Assert.NotNull(grant.ConsentRecordedUtc);                       // ...and the evidence for it
            Assert.Equal("v1", grant.WaiverVersion);
        }

        [Fact]
        public async Task ImmediateWithWaiver_still_grants_when_the_SPA_sent_no_waiver_yet_but_records_no_evidence()
        {
            // Tolerated absence (the frontend ticket follows): the buyer must not be left paid-no-access
            // over a missing metadata key, but a waiver must never be INVENTED — the evidence stays null
            // and the consumer logs a warning.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.ImmediateWithWaiver, CoolingOffDays = 14 };

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.Null(grant.ConsentRecordedUtc);
            Assert.Null(grant.WaiverVersion);
        }

        [Fact]
        public async Task A_waiver_consent_of_anything_other_than_true_is_not_consent()
        {
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.ImmediateWithWaiver, CoolingOffDays = 14 };
            var metadata = new Dictionary<string, string> { [CoolingOffPolicy.WaiverConsentMetadataKey] = "false" };

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(metadata), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.Null(grant.ConsentRecordedUtc);
            Assert.Null(grant.WaiverVersion);
        }

        [Fact]
        public async Task A_waiver_on_a_DelayedAccess_instance_delivers_immediately_and_records_the_evidence()
        {
            // KAN-71, THE regression. This case used to assert the opposite — that a DelayedAccess
            // instance ignores the waiver — and that is precisely the bug: a buyer who ticked "deliver now,
            // I give up my withdrawal right" paid and was then locked out for 14 days AND shown a withdraw
            // button. The waiver is a property of the TRANSACTION (art. 16(m) applies per purchase), so it
            // overrides the instance mode; the mode only decides what happens WITHOUT one.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.DelayedAccess, CoolingOffDays = 14 };
            var metadata = new Dictionary<string, string>
            {
                [CoolingOffPolicy.WaiverConsentMetadataKey] = "true",
                [CoolingOffPolicy.WaiverVersionMetadataKey] = "v1",
            };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(metadata), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.InRange(grant.AccessFromUtc, before, DateTime.UtcNow);    // immediate, NOT now+14
            Assert.NotNull(grant.ConsentRecordedUtc);                        // ...and the evidence for it
            Assert.Equal("v1", grant.WaiverVersion);
            // The consequence the buyer sees: the right was spent, so no withdraw affordance is offered on
            // this row and the API would refuse one. Asserted through the same predicate the SPA reads.
            Assert.False(CoolingOffPolicy.CanWithdraw(grant.AccessFromUtc, null, DateTime.UtcNow));
        }

        [Fact]
        public async Task A_collection_purchase_waived_on_a_DelayedAccess_instance_opens_the_whole_collection_at_once()
        {
            // The reported purchase was a COLLECTION (targetType 1). The grant carries the collection
            // target through unchanged, so the immediate AccessFromUtc opens every video in it — the
            // resolver's collection query is the same one the per-video case uses.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.DelayedAccess, CoolingOffDays = 14 };
            var collectionPrice = new ContentPriceInfo
            {
                Id = Guid.NewGuid(),
                StripePriceId = "price_onetime",
                TargetType = ContentTargetType.Collection,
                TargetId = CoolingOffTargetId,
                Active = true,
            };
            var metadata = new Dictionary<string, string> { [CoolingOffPolicy.WaiverConsentMetadataKey] = "true" };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(metadata), CoolingOffBuyer(), collectionPrice, settings);

            Assert.Equal(ContentTargetType.Collection, grant.TargetType);
            Assert.Equal(CoolingOffTargetId, grant.TargetId);
            Assert.InRange(grant.AccessFromUtc, before, DateTime.UtcNow);
            // No version sent alongside the consent — the current revision is recorded rather than nothing,
            // so the evidence trail still says WHICH text the buyer accepted.
            Assert.Equal(CoolingOffPolicy.CurrentWaiverVersion, grant.WaiverVersion);
        }

        [Fact]
        public async Task A_purchase_with_no_waiver_on_a_DelayedAccess_instance_is_still_delayed()
        {
            // The other half of KAN-71: overriding on a waiver must not weaken the default. Silence is not
            // consent, so this buyer keeps the statutory window — and the withdraw right that comes with it.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.DelayedAccess, CoolingOffDays = 14 };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.InRange(grant.AccessFromUtc, before.AddDays(14), DateTime.UtcNow.AddDays(14));
            Assert.Null(grant.ConsentRecordedUtc);
            Assert.Null(grant.WaiverVersion);
            Assert.True(CoolingOffPolicy.CanWithdraw(grant.AccessFromUtc, null, DateTime.UtcNow));
        }

        [Fact]
        public async Task Waiver_metadata_on_a_None_instance_records_no_evidence()
        {
            // None offers no withdrawal right at all, so there is nothing for a buyer to give up. Access is
            // immediate either way; writing consent here would fabricate a record of a waiver of a right
            // that never existed, so the evidence — and only the evidence — stays mode-gated.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.None, CoolingOffDays = 14 };
            var metadata = new Dictionary<string, string>
            {
                [CoolingOffPolicy.WaiverConsentMetadataKey] = "true",
                [CoolingOffPolicy.WaiverVersionMetadataKey] = "v1",
            };
            var before = DateTime.UtcNow;

            var grant = await ConsumeAndCaptureGrant(CoolingOffEvent(metadata), CoolingOffBuyer(), CoolingOffPrice(), settings);

            Assert.InRange(grant.AccessFromUtc, before, DateTime.UtcNow);
            Assert.Null(grant.ConsentRecordedUtc);
            Assert.Null(grant.WaiverVersion);
        }

        [Fact]
        public async Task A_previously_withdrawn_entitlement_does_not_block_a_re_purchase()
        {
            // The idempotency check must ignore WITHDRAWN rows — counting one as "already granted" would
            // take the money for the re-purchase and grant nothing.
            var settings = new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.None };
            var withdrawn = new List<EntitlementInfo>
            {
                new EntitlementInfo
                {
                    Id = Guid.NewGuid(),
                    TargetType = ContentTargetType.Video,
                    TargetId = CoolingOffTargetId,
                    StripePriceId = "price_onetime",
                    GrantedAtUtc = DateTime.UtcNow.AddDays(-30),
                    AccessFromUtc = DateTime.UtcNow.AddDays(-30),
                    WithdrawnAtUtc = DateTime.UtcNow.AddDays(-20),
                }
            };
            var entitlements = new FakeEntitlementRepository(withdrawn, allowGrants: true);

            var consumed = await Consume(CoolingOffEvent(), CoolingOffBuyer(), CoolingOffPrice(), null, null, null, null,
                fault => fault == null, settings, entitlements);

            Assert.True(consumed);
            Assert.NotNull(entitlements.LastGrant); // a NEW grant was written despite the withdrawn row
        }

        // ── minimal fakes ─────────────────────────────────────────────────────────────────────────
        internal class FakePaymentProvider : IPaymentProvider
        {
            private readonly PaymentWebhookEvent _evt;
            private readonly SubscriptionPeriod? _period;
            public FakePaymentProvider(PaymentWebhookEvent evt, SubscriptionPeriod? period = null) { _evt = evt; _period = period; }
            public PaymentMode Mode { get; init; } = PaymentMode.Standalone;
            public bool IsEnabled => true;
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => _evt;
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => _evt;
            public Task<System.Collections.Generic.IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, System.Collections.Generic.IReadOnlyCollection<string> rawTypes, System.Threading.CancellationToken ct = default) => throw new NotImplementedException();
            public bool EventBelongsToThisDeploy(string? eventAccountId) => true;
            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> HasActiveSubscriptionAsync(string customerId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => Task.FromResult(_period);
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) => Task.FromResult(_period);
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) => throw new NotImplementedException();
            public Task<bool> RefundLatestPaymentAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> RefundPaymentAsync(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscriptionsAsync(string customerId) => throw new NotImplementedException();
            // No card on file to settle in these tests; null simply skips invoice generation.
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId)
            {
                DefaultPaymentMethodCalls++;
                return Task.FromResult<PaymentSettlement?>(null);
            }
            public int DefaultPaymentMethodCalls { get; private set; }
        }

        internal class FakeUsersRepository : IUsersRepository
        {
            private readonly MyHubUserDto? _user;
            private readonly Exception? _failure;
            private readonly bool _recordWrites;
            public FakeUsersRepository(MyHubUserDto? user, Exception? failure = null, bool recordWrites = false)
            { _user = user; _failure = failure; _recordWrites = recordWrites; }
            // Writes throw unless a test opted in (an unexpected write surfaces as a fault); the cooling-off
            // schedule test opts in and inspects the dates written.
            public (DateTime Start, DateTime End)? LastDates { get; private set; }
            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId)
                => _failure != null ? Task.FromException<MyHubUserDto>(_failure) : Task.FromResult(_user!);
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId)
                => _recordWrites ? null : throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true)
            {
                if (!_recordWrites) throw new NotImplementedException();
                LastDates = (startDateUtc, endDateUtc);
                return true;
            }
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserAdmin(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }

        internal class FakeSubscriptionPlanService : ISubscriptionPlanService
        {
            public Task<bool> HasAnyProduct() => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> FetchSubscriptionPlanById(string subscriptionPlanId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> FetchSubscriptionPlan() => Task.FromResult(new SubscriptionPlanDto("prod_test", "Test plan", "Test plan"));
            public Task<SubscriptionPlanDto> UpdateSubscriptionPlan(SubscriptionPlanDto subscriptionPlan) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto subscriptionPlan) => throw new NotImplementedException();
            public Task<int> DeleteSubscriptionPlan(string subscriptionPlanId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> SaveSubscriptionPlan(SubscriptionPlanDto subscriptionPlan) => throw new NotImplementedException();
        }

        private class FakeContentPriceRepository : IContentPriceRepository
        {
            private readonly ContentPriceInfo? _cp;
            public FakeContentPriceRepository(ContentPriceInfo? cp) => _cp = cp;
            public Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType targetType, Guid targetId, long? unitAmount, string currency) => throw new NotImplementedException();
            public Task<System.Collections.Generic.List<string>> DeactivateForTarget(ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<System.Collections.Generic.List<string>> ReplaceActiveForTarget(ContentTargetType t, Guid id, string stripePriceId, long? amount, string currency) => throw new NotImplementedException();
            public Task<bool> DeactivateByStripePriceId(string stripePriceId) => throw new NotImplementedException();
            public Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId) => Task.FromResult(_cp);
            public Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
        }

        private class FakeEntitlementRepository : IEntitlementRepository
        {
            internal record Grant(string UserId, ContentTargetType TargetType, Guid TargetId, string StripePriceId,
                string PaymentReference, DateTime AccessFromUtc, DateTime? ConsentRecordedUtc, string? WaiverVersion);

            private readonly IReadOnlyList<EntitlementInfo> _owned;
            private readonly bool _allowGrants;
            public Grant? LastGrant { get; private set; }

            public FakeEntitlementRepository(IReadOnlyList<EntitlementInfo>? owned = null, bool allowGrants = false)
            {
                _owned = owned ?? new List<EntitlementInfo>();
                _allowGrants = allowGrants;
            }

            // Throws unless a test explicitly opted in: the fail-loud/idempotency tests expect NO grant to
            // be written, so an unexpected (or duplicate) grant surfaces as a fault instead of passing
            // silently. The cooling-off tests opt in and inspect what was recorded.
            public Task<Guid> AddEntitlement(string userId, ContentTargetType targetType, Guid targetId, string stripePriceId, string paymentReference,
                DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null)
            {
                if (!_allowGrants) throw new NotImplementedException();
                LastGrant = new Grant(userId, targetType, targetId, stripePriceId, paymentReference, accessFromUtc, consentRecordedUtc, waiverVersion);
                return Task.FromResult(Guid.NewGuid());
            }
            public Task<bool> HasVideoEntitlement(string userId, Guid videoId) => throw new NotImplementedException();
            public Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds) => throw new NotImplementedException();
            public Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId) => Task.FromResult(_owned);
            // Withdraw-path members: the webhook never touches them, so a call here is a fault.
            public Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId) => throw new NotImplementedException();
            public Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc) => throw new NotImplementedException();
            public Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference) => throw new NotImplementedException();
        }

        private class FakeStripeProductsService : IStripeProductsService
        {
            private readonly IList<PriceDto> _prices;
            public FakeStripeProductsService(IList<PriceDto>? prices = null) => _prices = prices ?? new List<PriceDto>();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => Task.FromResult(_prices);
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
        }

        private class FakeSettingsService : ISettingsService
        {
            private readonly MyHubSettingsModel _model;
            public FakeSettingsService(MyHubSettingsModel model) => _model = model;
            public MyHubSettingsModel Get() => _model;
            public Task Update(MyHubSettingsModel model) => throw new NotImplementedException();
        }

        internal class FakeBackgroundJobClient : IBackgroundJobClient
        {
            private readonly bool _captureJobs;
            public FakeBackgroundJobClient(bool captureJobs = false) => _captureJobs = captureJobs;
            public List<Job> Created { get; } = new();
            public string Create(Job job, IState state)
            {
                if (!_captureJobs) throw new NotImplementedException();
                Created.Add(job);
                return $"job-{Created.Count}";
            }
            public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotImplementedException();
        }
    }
}
