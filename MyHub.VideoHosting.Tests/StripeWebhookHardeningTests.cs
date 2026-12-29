using MyHub.StripeEvents.DTOs;
using MyHub.StripeEvents.MailboxService;
using MyHub.StripeEvents.MailboxService.Controllers;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-172: a scanner's POST to the public webhook route (body "1=1", no Stripe-Signature) used to travel
    /// to the API, throw an NRE on the null signature, be retried, fault and e-mail the operator the raw body —
    /// weekly. Covered here end to end: the mailbox refuses it at the edge; a legacy message already on the
    /// bus is acked without a fault or an e-mail; verified events are processed exactly once — including the
    /// ones the reconciliation job recovers from the Stripe API.
    /// </summary>
    public class StripeWebhookHardeningTests
    {
        private const string Secret = "whsec_kan172_test_secret";
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        // ── helpers ──────────────────────────────────────────────────────────────────────────────

        private static string EventJson(string id, string type, string dataObjectJson = "{\"id\":\"prod_1\",\"object\":\"product\",\"name\":\"Plan\",\"description\":\"Desc\"}") =>
            $"{{\"id\":\"{id}\",\"object\":\"event\",\"api_version\":\"{StripeConfiguration.ApiVersion}\",\"created\":{Now.ToUnixTimeSeconds()}," +
            $"\"type\":\"{type}\",\"data\":{{\"object\":{dataObjectJson}}}}}";

        private static string V1(string payload, long timestamp, string secret = Secret)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{payload}"))).ToLowerInvariant();
        }

        private static string SignatureHeader(string payload, long? timestamp = null, string secret = Secret)
        {
            var t = timestamp ?? Now.ToUnixTimeSeconds();
            return $"t={t},v1={V1(payload, t, secret)}";
        }

        private sealed class FixedTime : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static StripeStandalonePaymentProvider RealProvider() =>
            new(new StripeSecretKeyWrapper("sk_test_x"), new StripeWebhookSigningKeyWrapper(Secret), new ApplicationFeeWrapper(0.1m),
                null!, new ConfigurationBuilder().Build(), NullLogger<StripeStandalonePaymentProvider>.Instance);

        // ── mailbox: edge verification ───────────────────────────────────────────────────────────

        private static async Task<(IActionResult result, bool published, VerifiedStripeEvent? message)> PostToMailbox(
            string body, string? signature, string? secret = Secret)
        {
            var services = new ServiceCollection();
            services.AddMassTransitTestHarness();
            await using var provider = services.BuildServiceProvider(true);
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                var controller = new MailboxController(harness.Bus, new StripeWebhookSecret(secret, StripeWebhookSecret.ProductionKey),
                    new FixedTime(), NullLogger<MailboxController>.Instance);
                var http = new DefaultHttpContext();
                var bytes = Encoding.UTF8.GetBytes(body);
                http.Request.Body = new MemoryStream(bytes);
                http.Request.ContentLength = bytes.Length;
                http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
                if (signature != null) http.Request.Headers["Stripe-Signature"] = signature;
                controller.ControllerContext = new ControllerContext { HttpContext = http };

                var result = await controller.ReceiveStripeEvent();
                var message = harness.Published.Select<VerifiedStripeEvent>().FirstOrDefault()?.Context.Message;
                return (result, harness.Published.Select<VerifiedStripeEvent>().Any() || harness.Published.Select<StripeEventDTO>().Any(), message);
            }
            finally
            {
                await harness.Stop();
            }
        }

        private static int? Status(IActionResult r) => r switch
        {
            StatusCodeResult s => s.StatusCode,
            ObjectResult o => o.StatusCode ?? 200,
            _ => null
        };

        [Fact]
        public async Task Mailbox_rejects_the_1_eq_1_probe_with_400_and_publishes_nothing()
        {
            var (result, published, _) = await PostToMailbox("1=1", signature: null);
            Assert.Equal(400, Status(result));
            Assert.False(published);
        }

        [Fact]
        public async Task Mailbox_rejects_a_bad_signature_with_400()
        {
            var body = EventJson("evt_1", "product.updated");
            var (result, published, _) = await PostToMailbox(body, SignatureHeader(body, secret: "whsec_someone_else"));
            Assert.Equal(400, Status(result));
            Assert.False(published);
        }

        [Fact]
        public async Task Mailbox_rejects_a_signed_body_that_is_not_an_event_with_400()
        {
            var (result, published, _) = await PostToMailbox("1=1", SignatureHeader("1=1"));
            Assert.Equal(400, Status(result));
            Assert.False(published);
        }

        [Fact]
        public async Task Mailbox_publishes_a_verified_typed_event_and_returns_200()
        {
            var body = EventJson("evt_ok", "checkout.session.completed", "{\"id\":\"cs_1\",\"object\":\"checkout.session\"}");
            var (result, published, message) = await PostToMailbox(body, SignatureHeader(body));

            Assert.Equal(200, Status(result));
            Assert.True(published);
            Assert.NotNull(message);
            Assert.Equal("evt_ok", message!.EventId);
            Assert.Equal("checkout.session.completed", message.Type);
            Assert.Equal(Now.UtcDateTime, message.CreatedUtc);
            Assert.Null(message.Account);
            Assert.Equal(body, message.PayloadJson);
        }

        [Fact]
        public async Task Mailbox_fails_closed_with_503_when_the_signing_secret_is_missing()
        {
            var body = EventJson("evt_1", "product.updated");
            var (result, published, _) = await PostToMailbox(body, SignatureHeader(body), secret: " ");
            Assert.Equal(503, Status(result));
            Assert.False(published);
        }

        [Fact]
        public async Task Mailbox_refuses_a_body_over_the_size_limit_with_413()
        {
            var body = new string('a', MailboxController.MaxBodyBytes + 1);
            var (result, published, _) = await PostToMailbox(body, SignatureHeader(body));
            Assert.Equal(413, Status(result));
            Assert.False(published);
        }

        [Fact]
        public void Edge_verifier_rejects_a_signature_outside_the_300s_tolerance()
        {
            var body = EventJson("evt_1", "product.updated");
            var stale = Now.ToUnixTimeSeconds() - StripeEdgeVerifier.ToleranceSeconds - 1;
            Assert.Equal(EdgeRejection.InvalidSignature, StripeEdgeVerifier.Verify(body, SignatureHeader(body, stale), Secret, Now, out _));
        }

        [Fact]
        public void Edge_verifier_accepts_any_v1_entry_for_secret_rotation_and_ignores_v0()
        {
            var body = EventJson("evt_1", "product.updated");
            var t = Now.ToUnixTimeSeconds();
            // v0 carries the right digest but must not count; the second v1 is the valid one.
            var header = $"t={t},v0={V1(body, t)},v1={V1(body, t, "whsec_old")},v1={V1(body, t)}";
            Assert.Equal(EdgeRejection.None, StripeEdgeVerifier.Verify(body, header, Secret, Now, out var verified));
            Assert.Equal("evt_1", verified!.EventId);

            var v0Only = $"t={t},v0={V1(body, t)}";
            Assert.Equal(EdgeRejection.InvalidSignature, StripeEdgeVerifier.Verify(body, v0Only, Secret, Now, out _));
        }

        [Fact]
        public void Edge_verifier_does_not_reject_an_api_version_mismatch()
        {
            var body = EventJson("evt_1", "product.updated").Replace(StripeConfiguration.ApiVersion, "2019-01-01");
            Assert.Equal(EdgeRejection.None, StripeEdgeVerifier.Verify(body, SignatureHeader(body), Secret, Now, out _));
        }

        // ── consumer ─────────────────────────────────────────────────────────────────────────────

        private sealed class Harness : IAsyncDisposable
        {
            public ServiceProvider Provider { get; }
            public ITestHarness Bus { get; }
            public CountingPlans Plans { get; }
            public StripeEventFaultConsumerTests.FakeEmailService Email { get; } = new(throws: false);
            public string Db { get; } = Guid.NewGuid().ToString();

            public Harness(IPaymentProvider paymentProvider, CountingPlans plans, TimeSpan[]? retryIntervals = null)
            {
                Plans = plans;
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["AdminEmail"] = "operator@example.test", ["WebsiteName"] = "MyHub" })
                    .Build());
                services.AddSingleton<IBackgroundJobClient>(new StripeWebhookFailLoudTests.FakeBackgroundJobClient());
                services.AddScoped(_ => paymentProvider);
                services.AddScoped<IUsersRepository>(_ => new StripeWebhookFailLoudTests.FakeUsersRepository(null));
                services.AddScoped<ISubscriptionPlanService>(_ => plans);
                services.AddSingleton<IEmailService>(Email);
                services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Db));
                services.AddScoped<IProcessedStripeEventRepository, ProcessedStripeEventRepository>();
                services.AddScoped<StripeEventReconciliationJob>();
                services.AddMassTransitTestHarness(x =>
                {
                    x.AddConsumer<StripeMessageReceiver>();
                    x.AddConsumer<StripeEventFaultConsumer>();
                    if (retryIntervals != null)
                        x.UsingInMemory((context, cfg) =>
                        {
                            // The production policy with test-sized intervals.
                            cfg.UseMessageRetry(r => MessagingServiceExtensions.ConfigureRetryPolicy(r, retryIntervals));
                            cfg.ConfigureEndpoints(context);
                        });
                });
                Provider = services.BuildServiceProvider();
                Bus = Provider.GetRequiredService<ITestHarness>();
            }

            public async Task<Exception?> Deliver<T>(T message) where T : class
            {
                var id = NewId.NextGuid();
                await Bus.Bus.Publish(message, ctx => ctx.MessageId = id);
                // Polled, not Consumed.Any: the duplicate-claim path (EF in-memory key clash) can outlast the
                // harness's ~1 s inactivity window on a cold run.
                Assert.True(await Bus.WaitForConsumed<T>(id), "message was never consumed");
                await Bus.InactivityTask; // let any remaining retry attempts finish
                // With a retry policy the harness records one entry per attempt; the last one is the verdict.
                return Bus.Consumed.Select<T>(x => x.Context.MessageId == id).Last().Exception;
            }

            public async Task<ProcessedStripeEvent[]> Rows()
            {
                using var scope = Provider.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProcessedStripeEvents.ToArrayAsync();
            }

            public async ValueTask DisposeAsync()
            {
                await Bus.Stop();
                await Provider.DisposeAsync();
            }
        }

        [Fact]
        public async Task A_legacy_1_eq_1_message_is_acked_without_a_fault_or_an_email()
        {
            // The exact weekly incident: body "1=1", no signature header -> NRE inside Stripe.net.
            await using var h = new Harness(RealProvider(), new CountingPlans());
            await h.Bus.Start();

            var fault = await h.Deliver(new StripeEventDTO { JsonRequestBody = "1=1", StripeSignature = null! });

            Assert.Null(fault);
            Assert.False(await h.Bus.Published.Any<Fault<StripeEventDTO>>());
            Assert.Empty(h.Email.Sent);
            Assert.Empty(await h.Rows());
        }

        [Fact]
        public async Task A_legacy_message_with_a_bad_signature_is_acked_not_retried()
        {
            var plans = new CountingPlans();
            await using var h = new Harness(RealProvider(), plans, retryIntervals: new[] { TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10) });
            await h.Bus.Start();
            var body = EventJson("evt_bad", "product.updated");

            var fault = await h.Deliver(new StripeEventDTO { JsonRequestBody = body, StripeSignature = "t=1,v1=deadbeef" });

            Assert.Null(fault);
            Assert.Single(h.Bus.Consumed.Select<StripeEventDTO>()); // one attempt: non-retryable
            Assert.Equal(0, plans.Upserts);
            Assert.Empty(h.Email.Sent);
        }

        [Fact]
        public async Task A_verified_event_is_processed_once_and_a_duplicate_id_is_acked()
        {
            var plans = new CountingPlans();
            await using var h = new Harness(RealProvider(), plans);
            await h.Bus.Start();
            VerifiedStripeEvent Msg() => new() { EventId = "evt_once", Type = "product.updated", PayloadJson = EventJson("evt_once", "product.updated") };

            Assert.Null(await h.Deliver(Msg()));
            Assert.Null(await h.Deliver(Msg()));

            Assert.Equal(1, plans.Upserts);
            var row = Assert.Single(await h.Rows());
            Assert.Equal("evt_once", row.StripeEventId);
            Assert.NotNull(row.ProcessedUtc);
        }

        [Fact]
        public async Task An_unsupported_event_type_is_acked_without_a_record()
        {
            var plans = new CountingPlans();
            await using var h = new Harness(RealProvider(), plans);
            await h.Bus.Start();
            var msg = new VerifiedStripeEvent
            {
                EventId = "evt_cus", Type = "customer.created",
                PayloadJson = EventJson("evt_cus", "customer.created", "{\"id\":\"cus_1\",\"object\":\"customer\"}")
            };

            Assert.Null(await h.Deliver(msg));
            Assert.Equal(0, plans.Upserts);
            Assert.Empty(await h.Rows());
            Assert.Empty(h.Email.Sent);
        }

        [Fact]
        public async Task A_typed_message_whose_payload_is_not_an_event_is_acked_without_a_fault()
        {
            await using var h = new Harness(RealProvider(), new CountingPlans());
            await h.Bus.Start();

            Assert.Null(await h.Deliver(new VerifiedStripeEvent { EventId = "evt_x", Type = "product.updated", PayloadJson = "1=1" }));
            Assert.False(await h.Bus.Published.Any<Fault<VerifiedStripeEvent>>());
            Assert.Empty(h.Email.Sent);
        }

        [Fact]
        public async Task A_verified_event_with_no_data_object_does_not_throw_an_NRE()
        {
            // Null-safe projection: the renewal branch rejects it explicitly instead.
            await using var h = new Harness(RealProvider(), new CountingPlans());
            await h.Bus.Start();
            var payload = $"{{\"id\":\"evt_nodata\",\"object\":\"event\",\"type\":\"invoice.payment_succeeded\"}}";

            var fault = await h.Deliver(new VerifiedStripeEvent { EventId = "evt_nodata", Type = "invoice.payment_succeeded", PayloadJson = payload });

            Assert.IsType<UnprocessableBillingEventException>(fault);
        }

        [Fact]
        public async Task A_transient_failure_is_retried_and_then_succeeds()
        {
            var plans = new CountingPlans { FailuresBeforeSuccess = 2 };
            await using var h = new Harness(RealProvider(), plans,
                retryIntervals: new[] { TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10) });
            await h.Bus.Start();
            var msg = new VerifiedStripeEvent { EventId = "evt_retry", Type = "product.updated", PayloadJson = EventJson("evt_retry", "product.updated") };

            Assert.Null(await h.Deliver(msg));

            Assert.Equal(1, plans.Upserts);
            Assert.NotNull(Assert.Single(await h.Rows()).ProcessedUtc);
            Assert.False(await h.Bus.Published.Any<Fault<VerifiedStripeEvent>>());
        }

        [Fact]
        public void The_production_retry_window_outlasts_the_stale_claim_takeover()
        {
            var total = MessagingServiceExtensions.RetryIntervals.Aggregate(TimeSpan.Zero, (a, b) => a + b);
            Assert.Equal(TimeSpan.FromSeconds(470), total);
            Assert.True(total > StripeMessageReceiver.StaleClaimAfter);
        }

        [Fact]
        public async Task A_faulted_verified_event_alerts_with_identifiers_only()
        {
            await using var h = new Harness(RealProvider(), new CountingPlans());
            await h.Bus.Start();
            var payload = EventJson("evt_paid", "invoice.payment_succeeded",
                "{\"id\":\"in_1\",\"object\":\"invoice\",\"customer\":\"cus_42\",\"amount_paid\":1000}");

            await h.Deliver(new VerifiedStripeEvent { EventId = "evt_paid", Type = "invoice.payment_succeeded", PayloadJson = payload });
            Assert.True(await h.Bus.GetConsumerHarness<StripeEventFaultConsumer>().Consumed.Any<Fault<VerifiedStripeEvent>>());

            var sent = Assert.Single(h.Email.Sent);
            Assert.Contains("evt_paid", sent.Message);
            Assert.Contains("invoice.payment_succeeded", sent.Message);
            Assert.Contains("cus_42", sent.Message);
            Assert.DoesNotContain("amount_paid", sent.Message);
            Assert.DoesNotContain(payload, sent.Message);
        }

        // ── reconciliation ───────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Reconciliation_processes_an_unrecorded_event_and_skips_a_recorded_one()
        {
            var plans = new CountingPlans();
            var old = DateTime.UtcNow.AddHours(-2);
            var listing = new ListingProvider(new[]
            {
                new PaymentEventEnvelope { EventId = "evt_done", RawType = "product.updated", CreatedUtc = old, PayloadJson = EventJson("evt_done", "product.updated") },
                new PaymentEventEnvelope { EventId = "evt_lost", RawType = "product.updated", CreatedUtc = old, PayloadJson = EventJson("evt_lost", "product.updated") },
                new PaymentEventEnvelope { EventId = "evt_fresh", RawType = "product.updated", CreatedUtc = DateTime.UtcNow, PayloadJson = EventJson("evt_fresh", "product.updated") },
            });
            await using var h = new Harness(listing, plans);
            using (var scope = h.Provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ProcessedStripeEvents.Add(new ProcessedStripeEvent { StripeEventId = "evt_done", ClaimedUtc = old, ProcessedUtc = old });
                await db.SaveChangesAsync();
            }

            StripeReconciliationResult result;
            using (var scope = h.Provider.CreateScope())
                result = await scope.ServiceProvider.GetRequiredService<StripeEventReconciliationJob>().RunAsync();

            Assert.Equal(new StripeReconciliationResult(Listed: 3, AlreadyProcessed: 1, TooRecent: 1, Processed: 1, Failed: 0), result);
            Assert.Equal(1, plans.Upserts);
            var rows = await h.Rows();
            Assert.NotNull(Assert.Single(rows, r => r.StripeEventId == "evt_lost").ProcessedUtc);
            Assert.DoesNotContain(rows, r => r.StripeEventId == "evt_fresh");
            Assert.Equal(DateTime.UtcNow.AddHours(-StripeEventReconciliationJob.DefaultLookbackHours), listing.RequestedSince!.Value, TimeSpan.FromMinutes(1));
            Assert.Contains("checkout.session.completed", listing.RequestedTypes!);

            // A second run finds everything recorded: nothing is applied twice.
            using (var scope = h.Provider.CreateScope())
                result = await scope.ServiceProvider.GetRequiredService<StripeEventReconciliationJob>().RunAsync();
            Assert.Equal(2, result.AlreadyProcessed);
            Assert.Equal(0, result.Processed);
            Assert.Equal(1, plans.Upserts);
        }

        // ── fakes ────────────────────────────────────────────────────────────────────────────────

        internal sealed class CountingPlans : ISubscriptionPlanService
        {
            private int _upserts;
            private int _failuresLeft;
            public int Upserts => _upserts;
            public int FailuresBeforeSuccess { set => _failuresLeft = value; }

            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto subscriptionPlan)
            {
                if (Interlocked.Decrement(ref _failuresLeft) >= 0)
                    throw new TimeoutException("simulated transient DB failure");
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

        // The real parser, with the Stripe API listing replaced (no network: the tests never call Stripe).
        private sealed class ListingProvider : IPaymentProvider
        {
            private readonly IReadOnlyList<PaymentEventEnvelope> _events;
            private readonly StripeStandalonePaymentProvider _real = RealProvider();
            public DateTime? RequestedSince { get; private set; }
            public IReadOnlyCollection<string>? RequestedTypes { get; private set; }
            public ListingProvider(IReadOnlyList<PaymentEventEnvelope> events) => _events = events;

            public Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, CancellationToken ct = default)
            {
                RequestedSince = createdSinceUtc;
                RequestedTypes = rawTypes;
                return Task.FromResult(_events);
            }

            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => _real.ParseVerifiedWebhook(payloadJson);
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => _real.VerifyAndParseWebhook(rawJson, signature);
            public bool EventBelongsToThisDeploy(string? eventAccountId) => true;
            public PaymentMode Mode => PaymentMode.Standalone;
            public bool IsEnabled => true;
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
