using MyHub.StripeEvents.DTOs;
using MassTransit;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Settings;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    public class StripeMessageReceiver : IConsumer<StripeEventDTO>, IConsumer<VerifiedStripeEvent>
    {
        private readonly IBackgroundJobClient _backgroundJobClient;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly ILogger _logger;
        private readonly string _websiteName;

        public StripeMessageReceiver(IBackgroundJobClient backgroundJobClient,
             IServiceScopeFactory serviceScopeFactory, IConfiguration configuration, ILogger<StripeMessageReceiver> logger)
        {
            _logger = logger;
            _websiteName = configuration.GetValue<string>("WebsiteName");
            _serviceScopeFactory = serviceScopeFactory;
            _backgroundJobClient = backgroundJobClient;
        }

        // Transport swapped Azure Service Bus -> RabbitMQ via MassTransit. Payment specifics
        // (signature verification, accountId filtering, event classification) now live behind
        // IPaymentProvider; this consumer only orchestrates the vendor-neutral event.
        //
        // ACK POLICY (the queue equivalent of the webhook's HTTP status — the mailbox endpoint acks
        // Stripe as soon as the payload is published, so the broker, not Stripe, owns redelivery):
        //   * returning normally  = ACK — the event was fully processed, or is deliberately
        //                           irrelevant (other account / payments disabled / no-op type),
        //                           or is a redelivery of something already applied.
        //   * UnprocessableBillingEventException = PERMANENT REJECT — straight to the _error
        //                           (dead-letter) queue; the retry policy ignores this type because
        //                           a retry would reach the same verdict.
        //   * any other exception = TRANSIENT FAILURE — rethrown so MassTransit redelivers. It must
        //                           NEVER be swallowed: swallowing acks the message, the grant is
        //                           lost for good and the customer is left paid-but-no-access.
        //   * StripeEventRejectedException (KAN-172) = NOT AN EVENT — a signature or parse failure,
        //                           or an unsupported type. Logged and ACKED: no retry, no error queue,
        //                           no operator e-mail.

        /// <summary>
        /// The mailbox's signature-verified event (KAN-172). Trusted: parsed, NOT re-verified — see
        /// <see cref="VerifiedStripeEvent"/> for the trust boundary.
        /// </summary>
        public Task Consume(ConsumeContext<VerifiedStripeEvent> context)
        {
            var message = context.Message;
            return ProcessAsync(provider => provider.ParseVerifiedWebhook(message.PayloadJson), message.EventId, "verified");
        }

        /// <summary>
        /// LEGACY raw message, kept for anything still queued across the KAN-172 deploy. Verified here as
        /// before; a failure is now non-retryable (it never verifies on a retry either). A legacy message that
        /// sat in the queue past Stripe's 300 s signature tolerance also lands here — the reconciliation job
        /// picks that event up from the Stripe API instead.
        /// </summary>
        public Task Consume(ConsumeContext<StripeEventDTO> context)
        {
            var dto = context.Message;
            return ProcessAsync(provider => provider.VerifyAndParseWebhook(dto.JsonRequestBody, dto.StripeSignature), dto.StripeEventId, "legacy");
        }

        /// <summary>
        /// The reconciliation job's entry point (KAN-172): an event read from the Stripe API that the
        /// idempotency table has no completed record of. Same path as a bus delivery — same claim, same
        /// branches, same mark — so it can never be applied twice. Exceptions propagate to the caller.
        /// </summary>
        public Task ProcessReconciledEventAsync(PaymentEventEnvelope envelope) =>
            ProcessAsync(provider => provider.ParseVerifiedWebhook(envelope.PayloadJson), envelope.EventId, "reconciliation");

        private async Task ProcessAsync(Func<IPaymentProvider, PaymentWebhookEvent> parse, string? hintedEventId, string source)
        {
            // Set once this delivery owns the event's idempotency claim; a failure releases it (see catches).
            string? claimedEventId = null;

            _logger.LogInformation($"StripeMessageReceiver called ({source})");
            try
            {
                using (var scope = _serviceScopeFactory.CreateScope())
                {
                    var provider = scope.ServiceProvider.GetRequiredService<IPaymentProvider>();
                    if (!provider.IsEnabled)
                    {
                        _logger.LogInformation("Payments are not enabled (PaymentMode.None); ignoring received Stripe event.");
                        return;
                    }

                    PaymentWebhookEvent evt;
                    try
                    {
                        evt = parse(provider);
                    }
                    catch (Exception ex)
                    {
                        // Verification/parsing is pure (no I/O that could blip), so every failure here is final:
                        // a missing or bad signature (the "1=1" probe threw an NRE on its null header), a stale
                        // timestamp, or a body that is not an event. The exception TYPE and message only — the
                        // Stripe library messages carry no secret, and the body is never logged.
                        throw new StripeEventRejectedException($"signature verification or parsing failed ({ex.GetType().Name}: {ex.Message})", ex);
                    }

                    _logger.LogInformation($"Checking whether this deploy handles the Stripe event's accountId: {evt.AccountId} (type {evt.RawType})");
                    if (provider.EventBelongsToThisDeploy(evt.AccountId))
                    {
                        // Unsupported type: nothing to apply and nothing to retry. Acked before the claim so the
                        // idempotency table only ever records events this instance acts on.
                        if (evt.Type == PaymentEventType.Unknown)
                            throw new StripeEventRejectedException($"unsupported Stripe event type '{evt.RawType}' (event {evt.EventId})");

                        // Idempotency gate (KAN-103), deliberately AFTER the ownership check above: an event
                        // for another Stripe account must never be recorded as processed by this instance.
                        // The per-branch guards below stay as defence in depth, and are the ONLY guard for
                        // an event that carries no id.
                        var eventId = ResolveEventId(evt, hintedEventId);
                        List<Func<Task>> afterCommit;
                        if (eventId != null)
                        {
                            // ATOMIC (KAN-203): claim -> business writes -> mark-processed are ONE transaction.
                            // A failure (or a crash) anywhere in it commits nothing — no half-applied event, no
                            // claim left in flight — so the redelivery processes it exactly once. Everything
                            // that must not be repeated (e-mails, Hangfire scheduling) is collected and run only
                            // AFTER the commit; the unit itself may be replayed on a transient DB failure.
                            var gate = scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>();
                            afterCommit = await gate.ExecuteAtomicallyAsync(async () =>
                            {
                                // Fresh per attempt: a replayed attempt must not inherit the rolled-back one's actions.
                                var actions = new List<Func<Task>>();
                                var claim = await gate.TryClaimAsync(eventId, evt.RawType, StaleClaimAfter);
                                if (claim == StripeEventClaimResult.AlreadyProcessed)
                                {
                                    _logger.LogInformation($"Duplicate delivery of Stripe event {eventId} (type {evt.RawType}) — already processed; acknowledging without re-processing.");
                                    return actions;
                                }
                                if (claim == StripeEventClaimResult.InFlight)
                                    // Transient on purpose: a concurrent delivery is mid-processing. Retrying lets
                                    // it finish; acking now would lose the event if that delivery then fails.
                                    throw new StripeEventInFlightException(eventId);
                                claimedEventId = eventId;

                                await ApplyEventAsync(evt, scope.ServiceProvider, provider, actions);

                                await gate.MarkProcessedAsync(eventId);
                                return actions;
                            });
                            claimedEventId = null;
                        }
                        else
                        {
                            _logger.LogWarning($"Stripe event (type {evt.RawType}) carries no event id; processing without the idempotency gate (per-branch guards only).");
                            afterCommit = new List<Func<Task>>();
                            await ApplyEventAsync(evt, scope.ServiceProvider, provider, afterCommit);
                        }

                        // Post-commit side effects. Each action guards its own failure: the event is already
                        // applied and recorded, so a failure here must not make the message retry.
                        foreach (var action in afterCommit)
                            await action();
                    }
                    else
                    {
                        _logger.LogInformation($"Received an event intended for another Stripe account: {evt.AccountId}");
                    }
                }
            }
            catch (StripeEventRejectedException ex)
            {
                // NOT AN EVENT (KAN-172): ack. Warning, not Error — it is the expected outcome for a probe and
                // must not page anyone. Never rethrown, so it can reach neither the error queue nor the
                // fault e-mail. No claim is held at this point (both throws precede TryClaim); released anyway.
                await ReleaseClaim(claimedEventId);
                _logger.LogWarning($"Stripe message rejected and acknowledged without processing ({source}): {ex.Message}");
                return;
            }
            catch (UnprocessableBillingEventException ex)
            {
                // PERMANENTLY REJECTED: a billing-critical event we must not guess at. Log + rethrow so
                // MassTransit faults the message to the _error (dead-letter) queue instead of silently
                // finishing. The retry policy ignores this type — a retry reaches the same verdict.
                _logger.LogError(ex, $"Payment webhook PERMANENTLY REJECTED (dead-lettering, no retry): {ex.Message}");
                // The transaction already rolled the claim back; released anyway in case it was a stale
                // claim taken over (the rollback restores the old unfinished row), so a human re-queueing it
                // from the dead-letter queue gets it processed straight away.
                await ReleaseClaim(claimedEventId);
                throw;
            }
            catch (Exception e)
            {
                // Same reasoning as above: the rollback undid the claim; the release frees a restored stale row.
                await ReleaseClaim(claimedEventId);
                // FAILED — WILL RETRY: an unexpected/transient failure (DB outage, timeout, Stripe API
                // blip). This used to be swallowed, which acked the message and lost the event for good:
                // the money was taken and access never granted, with nothing left to redeliver.
                // Rethrowing hands the message back to MassTransit, which retries and finally
                // dead-letters it if the failure persists.
                _logger.LogError(e, $"Payment webhook FAILED, WILL RETRY ({e.GetType().Name}): {e.Message}");
                throw;
            }

            _logger.LogInformation("StripeMessageReceiver finished processing event");
        }

        /// <summary>
        /// The event's business writes, one branch per event type. Runs INSIDE the idempotency transaction
        /// (KAN-203) when the event has an id, so it may only do database writes and IDEMPOTENT calls — the
        /// unit can be replayed on a transient DB failure. The Stripe calls made here are all idempotent:
        /// reads (subscription period, plan prices) and SetDefaultPaymentMethod (sets the same payment method
        /// every time). Anything that must happen exactly once (invoice e-mail, the deferred-subscription
        /// Hangfire job) is appended to <paramref name="afterCommit"/> instead.
        /// </summary>
        private async Task ApplyEventAsync(PaymentWebhookEvent evt, IServiceProvider services, IPaymentProvider provider, List<Func<Task>> afterCommit)
        {
                        var userRepo = services.GetRequiredService<IUsersRepository>();
                        var subscriptonPlanService = services.GetRequiredService<ISubscriptionPlanService>();

                        if (evt.Type == PaymentEventType.ProductUpserted)
                        {
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");
                            if (!string.IsNullOrWhiteSpace(evt.ProductId))
                            {
                                await subscriptonPlanService.UpsertSubscriptionPlan(new DTOs.Stripe.SubscriptionPlanDto(evt.ProductId, evt.ProductName, evt.ProductDescription));
                                _logger.LogInformation($"StripeMessageReceiver product upserted: {evt.ProductId}");
                            }
                        }
                        else if (evt.Type == PaymentEventType.ProductDeleted)
                        {
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");
                            if (!string.IsNullOrWhiteSpace(evt.ProductId))
                            {
                                await subscriptonPlanService.DeleteSubscriptionPlan(evt.ProductId);
                                _logger.LogInformation($"StripeMessageReceiver product deleted: {evt.ProductId}");
                            }
                        }
                        else if (evt.Type == PaymentEventType.ConnectAccountUpdated)
                        {
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");
                            var connectAccountsSrv = services.GetRequiredService<IConnectAccountsService>();
                            await connectAccountsSrv.EnsureSaved(evt.ProductId);
                            _logger.LogInformation($"StripeMessageReceiver account updated: {evt.ProductId}");
                        }
                        else if (evt.Type == PaymentEventType.SubscriptionRenewed)
                        {
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");

                            // Authoritative period: the SUBSCRIPTION ITEM (dahlia moved current_period_*
                            // off the invoice line AND off the Subscription object). The invoice-line
                            // period (evt.PeriodStart/End) is only a last-resort fallback and is often
                            // null under dahlia — which is exactly what silently dropped grants before.
                            DateTime? periodStart = evt.PeriodStart;
                            DateTime? periodEnd = evt.PeriodEnd;
                            if (!string.IsNullOrWhiteSpace(evt.SubscriptionId))
                            {
                                var period = await provider.GetSubscriptionCurrentPeriodAsync(evt.SubscriptionId, evt.AccountId);
                                if (period != null)
                                {
                                    periodStart = period.CurrentPeriodStart;
                                    periodEnd = period.CurrentPeriodEnd;
                                }
                            }

                            // Fail loud, part 1: a renewal we can't ground in a real period must
                            // dead-letter, not vanish. The old code did evt.PeriodEnd.Value here; under
                            // dahlia that threw NRE into the generic catch and SILENTLY dropped the grant
                            // (customer left on -infinity dates — the bug that cost us hours).
                            if (string.IsNullOrWhiteSpace(evt.CustomerId) || !periodStart.HasValue || !periodEnd.HasValue)
                                throw new UnprocessableBillingEventException(
                                    $"invoice.payment_succeeded for customer '{evt.CustomerId}' (subscription '{evt.SubscriptionId}') could not resolve a billing period (start={periodStart}, end={periodEnd}); refusing to write a partial grant. Message dead-lettered for retry/investigation.");

                            // Fail loud, part 2: a paid renewal for a customer we don't have on file =
                            // paid-no-access. Dead-letter so it's visible/re-queueable instead of dropped.
                            var subscriber = await userRepo.GetUserByStripeCustomerId(evt.CustomerId);
                            if (subscriber == null)
                                throw new UnprocessableBillingEventException(
                                    $"invoice.payment_succeeded for Stripe customer '{evt.CustomerId}' (subscription '{evt.SubscriptionId}') but no matching user; subscription grant NOT written. Message dead-lettered.");

                            var invoicePeriodEnd = periodEnd.Value;
                            var accessPeriodEnd = new DateTime(invoicePeriodEnd.Year, invoicePeriodEnd.Month, invoicePeriodEnd.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
                            var res = userRepo.ChangeSubscriptionDatesUTC(evt.CustomerId, periodStart.Value, accessPeriodEnd, false);
                            // res==false here (user confirmed to exist) means EF saw no change — a benign
                            // idempotent redelivery of an already-granted period. Log, don't dead-letter.
                            if (res) _logger.LogInformation($"Subscription dates range for a Stripe Customer id: {evt.CustomerId} updated to {periodStart} - {accessPeriodEnd}");
                            else _logger.LogWarning($"ChangeSubscriptionDatesUTC updated 0 rows for customer {evt.CustomerId} (subscription {evt.SubscriptionId}); dates likely already current (idempotent redelivery).");

                            // Invoice only for a period this delivery actually granted. The invoice used to
                            // be sent BEFORE the check above, so every redelivery of an already-applied
                            // renewal e-mailed the customer a duplicate invoice PDF (KAN-102). Sent after the
                            // commit (KAN-203): a rolled-back attempt must not have e-mailed anything.
                            if (res && evt.AmountPaid.HasValue)
                            {
                                var amountPaid = evt.AmountPaid.Value;
                                var language = BuyerLanguage(evt);
                                afterCommit.Add(() => SendInvoiceSafely(evt.CustomerId, amountPaid, evt.Currency, language));
                            }
                        }
                        else if (evt.Type == PaymentEventType.CheckoutCompleted)
                        {
                            // No catch-all here on purpose: it used to swallow EVERY failure of the
                            // checkout path (including transient DB errors) and let the message ack,
                            // which is exactly how a paid checkout ended up granting nothing.
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");

                            // Per-instance cooling-off configuration, read ONCE for both branches below so a
                            // one-time grant and a subscription order completed by the same event can never
                            // disagree about the window. Read from the settings singleton (cached), not from
                            // appsettings — an admin change is live without a redeploy.
                            var coolingOffSettings = services.GetRequiredService<ISettingsService>().Get();
                            var coolingOffMode = coolingOffSettings.CoolingOffMode;
                            var coolingOffDays = CoolingOffPolicy.NormalizeDays(coolingOffSettings.CoolingOffDays);

                            if (evt.SessionMode != null && evt.SessionMode.Equals("payment"))
                            {
                                // ⚠ BILLING-REVIEW: a mode=payment session is EITHER a one-time lifetime
                                // content purchase (its price maps to a ContentPrice) OR the 14-day
                                // cooling-off subscription order. Split them; the cooling-off path below
                                // is unchanged.
                                // A successful parse ALWAYS yields a line-item price id for mode=payment
                                // (an ad-hoc price for the cooling-off inline price_data, or the mapped
                                // one-time price). A NULL means VerifyAndParseWebhook's line-item fetch
                                // FAILED — we can't tell one-time from cooling-off, so refuse to process
                                // (fail loud -> dead-letter) rather than risk creating an unwanted
                                // subscription from a one-time purchase.
                                if (string.IsNullOrWhiteSpace(evt.LineItemPriceId))
                                    throw new UnprocessableBillingEventException(
                                        $"checkout.session.completed (mode=payment) for Stripe customer {evt.CustomerId} has no resolvable line-item price id (line-item fetch failed); refusing to process as either one-time or cooling-off to avoid misclassification. Message dead-lettered for retry/investigation.");

                                var contentPriceRepo = services.GetRequiredService<IContentPriceRepository>();
                                var contentPrice = await contentPriceRepo.GetActiveByStripePriceId(evt.LineItemPriceId);

                                if (contentPrice != null)
                                {
                                    // One-time lifetime content purchase: grant an entitlement. Do NOT
                                    // schedule the Hangfire deferred subscription, do NOT mutate subscription
                                    // dates, and do NOT set a default payment method (all subscription-only).
                                    var buyer = await userRepo.GetUserByStripeCustomerId(evt.CustomerId);
                                    // Fail loud: a paid one-time purchase with no matching user = paid-no-access.
                                    // Throwing dead-letters the message so it's visible/re-queueable, rather than
                                    // silently dropping the entitlement. Login is required before purchase, so this
                                    // should never happen in the happy path.
                                    if (buyer == null)
                                        throw new UnprocessableBillingEventException(
                                            $"One-time content purchase (price {evt.LineItemPriceId}, payment {evt.PaymentReference}) completed for Stripe customer {evt.CustomerId} but no matching user; entitlement NOT granted — needs investigation. Message dead-lettered.");

                                    var entitlementRepo = services.GetRequiredService<IEntitlementRepository>();
                                    // Idempotency: the entitlement is lifetime, so one already covering this
                                    // exact target means this event was applied on an earlier delivery. Ack
                                    // without inserting a second grant row.
                                    // WITHDRAWN rows are excluded on purpose: after a withdrawal the buyer may
                                    // legally re-purchase the same target, and counting the dead row as
                                    // "already granted" would take the money and grant nothing.
                                    var ownedEntitlements = await entitlementRepo.GetUserEntitlements(buyer.Id.ToString());
                                    var alreadyGranted = ownedEntitlements != null && ownedEntitlements.Any(e =>
                                        e.TargetType == contentPrice.TargetType && e.TargetId == contentPrice.TargetId
                                        && e.WithdrawnAtUtc == null);

                                    if (alreadyGranted)
                                    {
                                        _logger.LogInformation($"User {buyer.Id} already holds a lifetime entitlement for {contentPrice.TargetType} {contentPrice.TargetId}; skipping duplicate grant (idempotent redelivery of payment {evt.PaymentReference}).");
                                    }
                                    else
                                    {
                                        // The buyer's OWN waiver, read before the mode is consulted (KAN-71).
                                        // It rides on the checkout session's metadata, which the server wrote
                                        // at session creation from the SPA's waiverAccepted flag — so it is a
                                        // Stripe-signed fact about this transaction, not a client claim
                                        // arriving on this request.
                                        var waiverAccepted = TryReadWaiverConsent(evt, out var evidenceVersion);

                                        // COOLING-OFF: when access starts is decided HERE, never by the client.
                                        // A waiver is per-purchase and beats the instance mode: a buyer who
                                        // asked for immediate delivery gets it even on a DelayedAccess
                                        // instance. Without one, DelayedAccess parks the grant until the
                                        // window closes and the other two modes unlock immediately.
                                        var accessFromUtc = CoolingOffPolicy.ComputeAccessFromUtc(
                                            coolingOffMode, coolingOffDays, DateTime.UtcNow, waiverAccepted);

                                        // Waiver evidence, recorded whenever the buyer actually consented AND
                                        // the instance offers a withdrawal right to give up. Recording it on a
                                        // None instance would fabricate a legal record, so the mode gates the
                                        // EVIDENCE — but no longer the ACCESS date above.
                                        DateTime? consentRecordedUtc = null;
                                        string? waiverVersion = null;
                                        if (waiverAccepted && CoolingOffPolicy.RecordsWaiverEvidence(coolingOffMode))
                                        {
                                            consentRecordedUtc = DateTime.UtcNow;
                                            waiverVersion = evidenceVersion;
                                        }
                                        else if (!waiverAccepted && coolingOffMode == CoolingOffMode.ImmediateWithWaiver)
                                        {
                                            // Tolerated, not silent: this mode promises immediate delivery on
                                            // the strength of a waiver, and we are about to deliver without
                                            // having recorded one. Access is still immediate because that is
                                            // what the configured mode means, but the evidence trail is
                                            // missing — which is exactly what this warning is for.
                                            _logger.LogWarning($"CoolingOffMode is ImmediateWithWaiver but checkout session for payment {evt.PaymentReference} (user {buyer.Id}, price {contentPrice.StripePriceId}) carried no '{CoolingOffPolicy.WaiverConsentMetadataKey}' metadata; granting immediate access WITHOUT recorded waiver consent evidence.");
                                        }

                                        await entitlementRepo.AddEntitlement(buyer.Id.ToString(), contentPrice.TargetType, contentPrice.TargetId,
                                            contentPrice.StripePriceId, evt.PaymentReference, accessFromUtc, consentRecordedUtc, waiverVersion);
                                        _logger.LogInformation($"Granted lifetime entitlement to user {buyer.Id} for {contentPrice.TargetType} {contentPrice.TargetId} (price {contentPrice.StripePriceId}, payment {evt.PaymentReference}); cooling-off mode {coolingOffMode}, buyer waiver {(waiverAccepted ? "accepted" : "not given")}, access starts {accessFromUtc:o}, waiver evidence {(consentRecordedUtc.HasValue ? waiverVersion : "none")}.");
                                    }
                                }
                                else
                                {
                                    var nowUtc = DateTime.UtcNow;
                                    // The SUBSCRIPTION cooling-off delay now reads the configured window
                                    // instead of a hard-coded 14. Only the DAYS are configurable here — this
                                    // path still always delays, whatever the mode says; aligning the two flows
                                    // is deliberately out of scope for this change. The start does not depend
                                    // on the price; the end does (one paid period of its interval), so it is
                                    // computed once the price is resolved below.
                                    var subscriptionStartDate = DeferredSubscriptionSchedule.For(null, nowUtc, coolingOffDays).StartUtc;
                                    var delay = subscriptionStartDate.Subtract(nowUtc);

                                    // Idempotency: a redelivery of a cooling-off order we already applied (the
                                    // deferred subscription job is scheduled AND the dates are written) must ack
                                    // cleanly — re-running would schedule a SECOND deferred subscription and
                                    // e-mail a duplicate invoice. Keyed on the start date only: the end date
                                    // depends on the price interval (not resolved yet, and resolving it here would
                                    // re-run the branch's Stripe calls on every redelivery), and the stored end
                                    // carries the repository's +3 h grace, so an exact end-date match never held.
                                    // An empty id is never looked up: it would match any user who has no Stripe customer yet.
                                    var existingBuyer = string.IsNullOrWhiteSpace(evt.CustomerId)
                                        ? null
                                        : await userRepo.GetUserByStripeCustomerId(evt.CustomerId);
                                    // Fail loud, before any Stripe call, date write or job: an order from a customer this
                                    // instance does not know (e.g. another instance on the same Stripe account) must not
                                    // schedule a subscription here.
                                    if (existingBuyer == null)
                                        throw new UnprocessableBillingEventException(
                                            $"Cooling-off checkout (payment {evt.PaymentReference}) completed for Stripe customer '{evt.CustomerId}' but no matching user; subscription NOT scheduled. Message dead-lettered.");

                                    if (!string.IsNullOrWhiteSpace(existingBuyer.HangfireJobId)
                                        && existingBuyer.SubscriptionStartDateUTC == subscriptionStartDate)
                                    {
                                        _logger.LogInformation($"Cooling-off checkout for Stripe customer {evt.CustomerId} was already applied (subscription scheduled from {subscriptionStartDate}, job {existingBuyer.HangfireJobId}); acknowledging redelivery without re-processing.");
                                    }
                                    else
                                    {
                                        var settlement = await provider.SetDefaultPaymentMethodAsync(evt.CustomerId, evt.PaymentReference, evt.AccountId);

                                        var stripeProductsService = services.GetRequiredService<IStripeProductsService>();

                                        var product = await subscriptonPlanService.FetchSubscriptionPlan();
                                        var prices = await stripeProductsService.GetStripePrices(product.Id);

                                        var desiredPrice = prices?.Where(p =>
                                            p.Currency.Equals(evt.Currency, StringComparison.InvariantCultureIgnoreCase)
                                            && p.UnitAmount == evt.AmountTotal).FirstOrDefault();

                                        // Explicit, logged failure path instead of an NRE on desiredPrice: the paid
                                        // amount/currency matches no recurring price on the plan (price edited or
                                        // deleted mid-checkout, wrong product). Guessing a price would bill the
                                        // customer wrongly, so reject permanently and keep it visible.
                                        if (desiredPrice == null)
                                            throw new UnprocessableBillingEventException(
                                                $"Cooling-off checkout for Stripe customer {evt.CustomerId} (payment {evt.PaymentReference}) paid {evt.AmountTotal} {evt.Currency}, but no matching recurring price exists on subscription plan '{product?.Id}'; refusing to schedule a subscription on a guessed price. Message dead-lettered for investigation.");

                                        // One paid period of the price's interval (KAN-185). The deferred
                                        // subscription's trial ends exactly where the locally granted access
                                        // ends, so the buyer is charged next for the period after the one they
                                        // already paid for with this order — not one day later.
                                        var schedule = DeferredSubscriptionSchedule.For(desiredPrice.RecurringInterval, nowUtc, coolingOffDays);
                                        var subscriptionEndDate = schedule.EndUtc;
                                        var trialEndUtc = schedule.TrialEndUtc;
                                        _logger.LogInformation($"Adding a subscription starting at {subscriptionStartDate} till {subscriptionEndDate} (price {desiredPrice.Id}, interval {desiredPrice.RecurringInterval}, trial end {trialEndUtc:o})");

                                        var res = userRepo.ChangeSubscriptionDatesUTC(evt.CustomerId, subscriptionStartDate, subscriptionEndDate);
                                        if (res) _logger.LogInformation($"Subscription dates range for a Stripe Customer id: {evt.CustomerId} updated to {subscriptionStartDate} - {subscriptionEndDate}");
                                        else _logger.LogWarning($"ChangeSubscriptionDatesUTC updated 0 rows for customer {evt.CustomerId}; dates likely already current (idempotent redelivery).");

                                        // The deferred subscription is scheduled only AFTER the commit (KAN-203).
                                        // Hangfire writes through its own connection, so a job scheduled inside the
                                        // transaction would survive a rollback, and the redelivery would schedule a
                                        // SECOND one — two subscriptions, the buyer charged twice. Scheduled after
                                        // the commit, a failure can at worst leave the order without its renewal
                                        // job, which is logged Critical with every id needed to schedule it by hand.
                                        var priceId = desiredPrice.Id;
                                        var customerId = evt.CustomerId;
                                        var language = BuyerLanguage(evt);
                                        var checkoutService = services.GetRequiredService<ICheckoutService>();
                                        afterCommit.Add(() =>
                                        {
                                            string jobIdentifier;
                                            try
                                            {
                                                jobIdentifier = _backgroundJobClient.Schedule(() => checkoutService.CreateDeferredSubscriptionUntil(customerId, priceId, trialEndUtc, language), delay);
                                            }
                                            catch (Exception ex)
                                            {
                                                _logger.LogCritical(ex, $"Cooling-off order for Stripe customer {customerId} was applied (access dates written, event recorded as processed) but scheduling its deferred subscription FAILED; schedule CreateDeferredSubscriptionUntil(customer {customerId}, price {priceId}, trial end {trialEndUtc:o}) by hand or the subscription will never start.");
                                                return Task.CompletedTask;
                                            }
                                            try
                                            {
                                                if (!string.IsNullOrWhiteSpace(jobIdentifier)) userRepo.AssignHangfireJobIdToUser(customerId, jobIdentifier);
                                            }
                                            catch (Exception ex)
                                            {
                                                // The job IS scheduled and will run; only the user's pointer to it is missing.
                                                _logger.LogError(ex, $"Deferred subscription job {jobIdentifier} scheduled for Stripe customer {customerId}, but recording the job id on the user failed.");
                                            }
                                            return Task.CompletedTask;
                                        });

                                        // Deliberate swallow inside SendInvoiceSafely: the access grant already
                                        // succeeded. Retrying the whole event over a failed PDF/e-mail would
                                        // re-run the billing path for a non-billing failure.
                                        if (settlement != null)
                                            afterCommit.Add(() => SendInvoiceSafely(customerId, settlement.AmountReceived, settlement.Currency, language));
                                    }
                                } // end cooling-off (else) branch
                            }
                            _logger.LogInformation($"Session completed for a subscription with mode of: {evt.SessionMode}");
                        }
                        else if (evt.Type == PaymentEventType.PaymentRefunded)
                        {
                            _logger.LogInformation($"StripeMessageReceiver with event type of {evt.RawType}");
                            // Decided from the event alone. No payment intent: nothing to match, so nothing changes.
                            if (string.IsNullOrWhiteSpace(evt.PaymentReference))
                            {
                                _logger.LogWarning($"charge.refunded event {evt.EventId} carries no payment intent; nothing changed.");
                                return;
                            }
                            var refundEntitlements = services.GetRequiredService<IEntitlementRepository>();
                            var refundedEntitlement = await refundEntitlements.GetByPaymentReference(evt.PaymentReference);
                            if (evt.Refunded != true)
                            {
                                _logger.LogInformation($"Partial refund of payment {evt.PaymentReference} ({evt.AmountRefunded} of {evt.AmountTotal} {evt.Currency}, {(refundedEntitlement != null ? "one-off purchase" : "no entitlement")}); nothing changed.");
                                return;
                            }
                            // A one-off purchase: withdraw its entitlement; subscription dates are not this payment's.
                            if (refundedEntitlement != null)
                            {
                                if (refundedEntitlement.WithdrawnAtUtc == null)
                                    await refundEntitlements.MarkWithdrawn(refundedEntitlement.Id, DateTime.UtcNow);
                                _logger.LogInformation($"Full refund of payment {evt.PaymentReference}: entitlement {refundedEntitlement.Id} is withdrawn.");
                                return;
                            }
                            // No entitlement: treated as a subscription payment, as before.
                            var res = userRepo.ChangeSubscriptionDatesUTC(evt.CustomerId, DateTime.UtcNow.Subtract(TimeSpan.FromHours(1)), DateTime.UtcNow.Subtract(TimeSpan.FromHours(1)), false);
                            if (res) _logger.LogInformation($"SubscriptionEndDateUTC of Stripe Customer id: {evt.CustomerId} updated to {DateTime.UtcNow}");
                            else _logger.LogError($"Database result of SubscriptionEndDateUTC update was false for customer with id: {evt.CustomerId}");
                        }
                        else if (evt.Type == PaymentEventType.Ignored)
                        {
                            // Recognised, deliberately no-op (e.g. dahlia's invoice_payment.paid /
                            // invoice.paid duplicates of invoice.payment_succeeded). Not a warning.
                            _logger.LogInformation($"Ignoring recognised no-op Stripe event type: {evt.RawType}");
                        }
                        else
                        {
                            _logger.LogWarning($"Unexpected Stripe event's type: {evt.RawType}");
                        }
        }

        /// <summary>
        /// An unfinished claim older than this is treated as abandoned (its delivery died mid-processing
        /// without releasing it) and may be taken over. Far above how long one event takes to process.
        /// </summary>
        internal static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The idempotency key: the id from the signature-VERIFIED event, never the mailbox's unverified
        /// copy on the DTO (which is only cross-checked). Null when the event has no id — the caller then
        /// falls back to the per-branch guards rather than throwing.
        /// </summary>
        private string? ResolveEventId(PaymentWebhookEvent evt, string? hintedEventId)
        {
            var verified = string.IsNullOrWhiteSpace(evt.EventId) ? null : evt.EventId;
            if (verified != null && !string.IsNullOrWhiteSpace(hintedEventId) && hintedEventId != verified)
                _logger.LogWarning($"Message-supplied Stripe event id {hintedEventId} does not match the parsed event id {verified}; deduplicating on the parsed one.");
            return verified;
        }

        // Best-effort: if even this fails (DB still down) the stale-claim takeover eventually frees the event.
        private async Task ReleaseClaim(string? eventId)
        {
            if (eventId == null) return;
            try
            {
                using var scope = _serviceScopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IProcessedStripeEventRepository>().ReleaseAsync(eventId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not release the idempotency claim for Stripe event {eventId}; a redelivery within {StaleClaimAfter.TotalMinutes} minutes will be retried until the claim goes stale.");
            }
        }

        /// <summary>
        /// Reads the immediate-delivery waiver consent out of the checkout session's metadata (the
        /// contract the SPA writes at checkout). Returns false when the key is absent or is anything
        /// other than an explicit "true" — consent is opt-in, so anything ambiguous counts as NO consent.
        /// <paramref name="waiverVersion"/> is the revision the buyer actually saw, falling back to the
        /// current one when the SPA sent consent without a version.
        /// </summary>
        private static bool TryReadWaiverConsent(PaymentWebhookEvent evt, out string waiverVersion)
        {
            waiverVersion = CoolingOffPolicy.CurrentWaiverVersion;
            var metadata = evt.Metadata;
            if (metadata == null || metadata.Count == 0) return false;
            if (!metadata.TryGetValue(CoolingOffPolicy.WaiverConsentMetadataKey, out var consent)) return false;
            if (!string.Equals(consent?.Trim(), "true", StringComparison.OrdinalIgnoreCase)) return false;

            if (metadata.TryGetValue(CoolingOffPolicy.WaiverVersionMetadataKey, out var version) && !string.IsNullOrWhiteSpace(version))
                waiverVersion = version.Trim();
            return true;
        }

        // The language the buyer used at checkout, or null when the event carries none.
        private static string? BuyerLanguage(PaymentWebhookEvent evt)
            => evt.Metadata != null && evt.Metadata.TryGetValue(InvoiceLanguage.MetadataKey, out var language) ? language : null;

        // A post-commit invoice: the grant is already committed, so a PDF/e-mail failure is logged, never rethrown.
        private async Task SendInvoiceSafely(string stripeCustomerId, decimal amount, string currency, string? language)
        {
            try
            {
                await ProcessInvoice(stripeCustomerId, amount, currency, language);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"An exception occured while generating an invoice for {stripeCustomerId}");
            }
        }

        // internal (not private) so the abort paths can be unit-tested directly — see ProcessInvoiceTests.
        internal async Task ProcessInvoice(string stripeCustomerId, decimal amount, string currency, string? language = null)
        {
            MyHubUserDto? user;
            MerchantDto? merchant;
            using (var scope = _serviceScopeFactory.CreateScope())
            {
                var usersRepo = scope.ServiceProvider.GetRequiredService<IUsersRepository>();
                var merchantRepository = scope.ServiceProvider.GetRequiredService<IMerchantRepository>();
                user = await usersRepo.GetUserByStripeCustomerId(stripeCustomerId);
                merchant = await merchantRepository.GetMerchant();
            }

            if (user?.Address == null)
                _logger.LogCritical($"No address for user: {user?.UserEmail} found, aborting invoice generation");
            if (merchant == null)
                _logger.LogCritical($"No merchant found, aborting invoice generation");

            // Actually abort, as both diagnostics above say. A null user (no row for this Stripe
            // customer) used to fall through and throw an NRE, which the callers then swallowed.
            if (merchant == null || user?.Address == null)
                return;

            using (var scope = _serviceScopeFactory.CreateScope())
            {
                var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
                var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();

                _logger.LogInformation($"Starting Invoice generation, is emailService null? {emailService == null}");
                var invoiceData = await invoiceService.GenerateInvoicePdf(amount, currency, user.Address, merchant);
                if (invoiceData == null) return;   // incomplete merchant details, logged by the service
                _logger.LogInformation($"Invoice {invoiceData.InvoiceNumber}, generated successfully");
                var mailLanguage = LanguagePolicy.IsValidCode(language) ? language : InstanceLanguage(scope.ServiceProvider);
                var res = await emailService.SendInvoiceAsync(user.UserEmail, invoiceData.InvoiceNumber, _websiteName, invoiceData, mailLanguage);
                _logger.LogInformation($"Invoice generation finished, result of IEmailService.SendInvoiceAsync(args) = {res}");
            }
        }

        // The language the instance's SPA starts in, else the one its authored content falls back to.
        private static string InstanceLanguage(IServiceProvider services)
        {
            var settings = services.GetRequiredService<ISettingsService>().Get();
            var branded = settings.Branding?.DefaultLanguage;
            return LanguagePolicy.IsValidCode(branded) ? branded! : LanguagePolicy.DefaultLanguage(settings);
        }
    }
}
