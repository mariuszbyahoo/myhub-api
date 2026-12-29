using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// The statutory withdrawal ("cooling-off") path for ONE-TIME content purchases. Replaces what
    /// POST /Users/OrderCancellation used to do to a one-time buyer: it deleted a Hangfire job that
    /// never existed (NRE -> 500, BUG-ORDERCANCEL-500), refunded the customer's LATEST payment rather
    /// than this purchase, and reported the whole thing as a bare bool. ⚠ BILLING-REVIEW.
    /// <para>
    /// No Hangfire here by design: a one-time entitlement carries its whole state in its dates
    /// (AccessFromUtc / WithdrawnAtUtc), so there is no scheduled job to cancel.
    /// </para>
    /// <para>
    /// KAN-40: the withdrawal right belongs to the ENTITLEMENT, not to the instance's current
    /// CoolingOffMode. The mode is configuration — it decides what FUTURE buyers are offered. What a
    /// given buyer was actually promised is already recorded on their row as AccessFromUtc, so that is
    /// what this path reads. A creator switching the instance to None can no longer retroactively
    /// cancel a delayed-unlock window somebody already paid under.
    /// </para>
    /// </summary>
    public class WithdrawalService : IWithdrawalService
    {
        private readonly IEntitlementRepository _entitlements;
        private readonly ISettingsService _settings;
        private readonly ICheckoutService _checkout;
        private readonly ILogger<WithdrawalService> _logger;

        public WithdrawalService(IEntitlementRepository entitlements, ISettingsService settings,
            ICheckoutService checkout, ILogger<WithdrawalService> logger)
        {
            _entitlements = entitlements;
            _settings = settings;
            _checkout = checkout;
            _logger = logger;
        }

        public async Task<WithdrawalResult> WithdrawFromPurchase(string userId, Guid entitlementId)
        {
            if (string.IsNullOrWhiteSpace(userId) || entitlementId == Guid.Empty)
                return WithdrawalResult.Refused(WithdrawalOutcome.EntitlementNotFound, entitlementId,
                    "No such entitlement for this account.");

            // The instance's CURRENT CoolingOffMode is read for the AUDIT TRAIL ONLY and never gates a
            // decision below (KAN-40) — a withdrawal that succeeds on an instance now configured None is
            // the point of this path, and the log has to make that legible when someone asks why money
            // moved. Read through ISettingsService (memory-cached) so it reflects live configuration.
            var currentMode = _settings.Get().CoolingOffMode;

            // 1. Ownership. The repository filters on the caller's id, so someone else's entitlement is
            // simply absent — indistinguishable from a non-existent one, and never refundable here.
            var entitlement = await _entitlements.GetOwnedEntitlement(entitlementId, userId);
            if (entitlement == null)
            {
                _logger.LogWarning($"Withdrawal refused: entitlement {entitlementId} does not exist or is not owned by user {userId}.");
                return WithdrawalResult.Refused(WithdrawalOutcome.EntitlementNotFound, entitlementId,
                    "No such entitlement for this account.");
            }

            // 2. The right itself — decided from THIS ROW'S dates by CoolingOffPolicy.EvaluateWithdrawal,
            // never re-implemented here (KAN-41). The same predicate answers the CanWithdraw hint the SPA
            // gates its withdraw button on, so what a buyer is shown and what this path will honour cannot
            // drift: if the button appears, this method agrees.
            //
            // The window rule it applies subsumes the mode gate KAN-40 removed rather than loosening it:
            // CoolingOffPolicy.ComputeAccessFromUtc returns nowUtc verbatim for None and
            // ImmediateWithWaiver, and AddEntitlement (the only writer of the column; the KAN-27 migration
            // backfilled legacy rows to GrantedAtUtc) stores exactly that. So a purchase made under either
            // of those modes has an AccessFromUtc in the past by the time any HTTP withdraw can reach
            // here, and is refused on the merits — window closed — instead of by a global flag.
            //
            // KAN-71 widened that set rather than changing this path: a purchase the BUYER waived gets the
            // same immediate AccessFromUtc whatever the mode, so it too is refused here on the merits. That
            // is the intended consequence — waiving the right is what spends it.
            var nowUtc = DateTime.UtcNow;
            var eligibility = CoolingOffPolicy.EvaluateWithdrawal(entitlement.AccessFromUtc, entitlement.WithdrawnAtUtc, nowUtc);
            switch (eligibility)
            {
                case WithdrawalEligibility.Eligible:
                    break;   // fall through to the refund below

                // Refusing here is what stops a double refund on a double-click.
                case WithdrawalEligibility.AlreadyWithdrawn:
                    _logger.LogInformation($"Withdrawal refused: entitlement {entitlementId} was already withdrawn at {entitlement.WithdrawnAtUtc:o}.");
                    return WithdrawalResult.Refused(WithdrawalOutcome.AlreadyWithdrawn, entitlementId,
                        "This purchase has already been withdrawn.");

                // Fails CLOSED. Unreachable in practice (AddEntitlement always writes the date; the
                // migration backfilled the rest), so log it as the data defect it would be.
                case WithdrawalEligibility.WindowUnknown:
                    _logger.LogError($"Withdrawal refused: entitlement {entitlementId} (user {userId}) has a NULL AccessFromUtc, so its cooling-off window cannot be established. Row provenance is unknown — investigate.");
                    return WithdrawalResult.Refused(WithdrawalOutcome.WindowElapsed, entitlementId,
                        "The cooling-off window for this purchase cannot be established, so it can no longer be withdrawn.");

                case WithdrawalEligibility.WindowElapsed:
                    _logger.LogInformation($"Withdrawal refused: cooling-off window for entitlement {entitlementId} closed at {entitlement.AccessFromUtc:o} (now {nowUtc:o}); instance mode is currently {currentMode}.");
                    return WithdrawalResult.Refused(WithdrawalOutcome.WindowElapsed, entitlementId,
                        "The cooling-off window for this purchase has closed.");

                // A case added to the policy but not mapped here must NOT fall into the refund path.
                default:
                    _logger.LogError($"Withdrawal refused: unhandled eligibility {eligibility} for entitlement {entitlementId} (user {userId}). CoolingOffPolicy gained a case this service does not map — fix the mapping.");
                    return WithdrawalResult.Refused(WithdrawalOutcome.WindowElapsed, entitlementId,
                        "This purchase can no longer be withdrawn.");
            }

            // 3. Refund THIS purchase's payment — the PaymentIntent recorded on the row, never the
            // customer's latest payment.
            var refunded = await _checkout.RefundPayment(entitlement.PaymentReference);
            if (!refunded)
            {
                // ATOMICITY: no WithdrawnAtUtc is written, so the buyer keeps the content they paid for.
                // The withdraw stays retryable once the provider-side problem is cleared.
                _logger.LogError($"Refund of payment {entitlement.PaymentReference} for entitlement {entitlementId} (user {userId}) FAILED; entitlement left ACTIVE and not withdrawn.");
                return WithdrawalResult.Refused(WithdrawalOutcome.RefundFailed, entitlementId,
                    "The refund could not be completed, so the purchase was not withdrawn. Please try again later.");
            }

            // 4. Revoke access. Conditional on the row still being active, so a concurrent withdraw that
            // won the race keeps its own timestamp.
            var withdrawnAtUtc = DateTime.UtcNow;
            var marked = await _entitlements.MarkWithdrawn(entitlementId, withdrawnAtUtc);
            if (!marked)
            {
                // The refund's own charge.refunded event can withdraw the row before this mark. One refund,
                // one withdrawn row: success, with the timestamp already written.
                var current = await _entitlements.GetOwnedEntitlement(entitlementId, userId);
                if (current?.WithdrawnAtUtc != null)
                {
                    _logger.LogInformation($"User {userId} withdrew from entitlement {entitlementId}: payment {entitlement.PaymentReference} refunded; the refund event had already marked it withdrawn at {current.WithdrawnAtUtc:o}.");
                    return WithdrawalResult.Ok(entitlementId, current.WithdrawnAtUtc.Value);
                }

                // The refund above already went through, so this is not a plain "already withdrawn":
                // two refunds may now exist for one purchase. Surface it as a conflict AND log loudly —
                // it needs a human at the payment provider, not a retry.
                _logger.LogError($"Entitlement {entitlementId} (user {userId}) could not be marked withdrawn after its refund succeeded — the row is gone. A DUPLICATE REFUND of payment {entitlement.PaymentReference} may exist; verify at the payment provider.");
                return WithdrawalResult.Refused(WithdrawalOutcome.AlreadyWithdrawn, entitlementId,
                    "This purchase has already been withdrawn.");
            }

            _logger.LogInformation($"User {userId} withdrew from entitlement {entitlementId}: payment {entitlement.PaymentReference} refunded and access revoked at {withdrawnAtUtc:o} (window ran to {entitlement.AccessFromUtc:o}). Instance cooling-off mode is currently {currentMode} — honoured because the WINDOW ON THIS ROW was still open, which is what the buyer was promised at purchase.");
            return WithdrawalResult.Ok(entitlementId, withdrawnAtUtc);
        }
    }
}
