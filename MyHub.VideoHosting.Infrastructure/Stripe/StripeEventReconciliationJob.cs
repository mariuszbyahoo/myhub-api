using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Stripe;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>Counts from one reconciliation run (logged, and asserted by the tests).</summary>
    public sealed record StripeReconciliationResult(int Listed, int AlreadyProcessed, int TooRecent, int Processed, int Failed);

    /// <summary>
    /// KAN-172 backstop. The mailbox answers Stripe 2xx as soon as an event is PUBLISHED, so Stripe never
    /// retries a failure on the consumer side: a message that faulted, or a legacy message that went stale in
    /// the queue across a deploy, would otherwise be lost. Hourly (Hangfire), this lists Stripe's own record of
    /// the handled event types for the last <see cref="LookbackHoursKey"/> hours and processes every one the
    /// idempotency table has no COMPLETED record of — through <see cref="StripeMessageReceiver"/>, the same
    /// path as a bus delivery, so the claim/mark gate makes a double application impossible.
    /// </summary>
    public class StripeEventReconciliationJob
    {
        public const string RecurringJobId = "stripe-event-reconciliation";
        public const string LookbackHoursKey = "StripeReconciliation:LookbackHours";
        public const int DefaultLookbackHours = 72;

        /// <summary>
        /// Events younger than this are left to the bus: they may still be inside the consumer's retry window
        /// (7 min 50 s), and racing it would only produce in-flight skips.
        /// </summary>
        public static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(15);

        /// <summary>The Stripe types the consumer acts on (see StripePaymentProviderBase.Project).</summary>
        public static readonly IReadOnlyCollection<string> HandledEventTypes = new[]
        {
            EventTypes.ProductCreated, EventTypes.ProductUpdated, EventTypes.ProductDeleted,
            EventTypes.AccountUpdated, EventTypes.InvoicePaymentSucceeded,
            EventTypes.CheckoutSessionCompleted, EventTypes.ChargeRefunded
        };

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<StripeEventReconciliationJob> _logger;

        public StripeEventReconciliationJob(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<StripeEventReconciliationJob> logger)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
        }

        // No Hangfire retry and no overlap: the next hourly run is the retry, and the list it reads overlaps.
        [AutomaticRetry(Attempts = 0)]
        [DisableConcurrentExecution(timeoutInSeconds: 600)]
        public async Task<StripeReconciliationResult> RunAsync(CancellationToken ct = default)
        {
            var lookbackHours = _configuration.GetValue<int?>(LookbackHoursKey) is int h && h > 0 ? h : DefaultLookbackHours;
            var now = DateTime.UtcNow;

            IReadOnlyList<PaymentEventEnvelope> events;
            using (var scope = _scopeFactory.CreateScope())
            {
                var provider = scope.ServiceProvider.GetRequiredService<IPaymentProvider>();
                if (!provider.IsEnabled)
                    return new StripeReconciliationResult(0, 0, 0, 0, 0);
                events = await provider.ListRecentEventsAsync(now.AddHours(-lookbackHours), HandledEventTypes, ct);
            }

            int alreadyProcessed = 0, tooRecent = 0, processed = 0, failed = 0;
            foreach (var envelope in events)
            {
                ct.ThrowIfCancellationRequested();
                if (envelope.CreatedUtc > now - MinimumAge)
                {
                    tooRecent++;
                    continue;
                }

                using var scope = _scopeFactory.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().IsProcessedAsync(envelope.EventId, ct))
                {
                    alreadyProcessed++;
                    continue;
                }

                try
                {
                    _logger.LogWarning($"Reconciliation: Stripe event {envelope.EventId} ({envelope.RawType}, created {envelope.CreatedUtc:o}) has no completed record; processing it now.");
                    var receiver = ActivatorUtilities.CreateInstance<StripeMessageReceiver>(scope.ServiceProvider);
                    await receiver.ProcessReconciledEventAsync(envelope);
                    processed++;
                }
                catch (Exception ex)
                {
                    // One bad event must not stop the rest; its claim was released, so the next run retries it.
                    failed++;
                    _logger.LogError(ex, $"Reconciliation could not process Stripe event {envelope.EventId} ({envelope.RawType}); it will be retried on the next run while it is inside the {lookbackHours} h window.");
                }
            }

            var result = new StripeReconciliationResult(events.Count, alreadyProcessed, tooRecent, processed, failed);
            _logger.LogInformation($"Stripe reconciliation over the last {lookbackHours} h: {result}.");
            return result;
        }
    }
}
