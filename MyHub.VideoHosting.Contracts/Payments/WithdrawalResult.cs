using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Why a withdrawal (statutory cooling-off cancellation of a ONE-TIME content purchase) succeeded
    /// or was refused. Every refusal is a NAMED case rather than a bool, because the endpoint must map
    /// each one to a distinct 4xx + machine-readable code — the old boolean contract is exactly why a
    /// refusal was indistinguishable from a crash (BUG-ORDERCANCEL-500).
    /// </summary>
    public enum WithdrawalOutcome
    {
        /// <summary>Refund accepted by the payment provider AND the entitlement marked withdrawn.</summary>
        Withdrawn = 0,

        /// <summary>No entitlement with that id belongs to the caller. Also covers "someone else's id".</summary>
        EntitlementNotFound = 1,

        /// <summary>The entitlement already carries a WithdrawnAtUtc — refunding again would double-refund.</summary>
        AlreadyWithdrawn = 2,

        /// <summary>
        /// RETIRED as of KAN-40 and NO LONGER RETURNED by the one-time withdrawal path. It used to mean
        /// "this instance's CoolingOffMode is not DelayedAccess", but a global setting must not
        /// retroactively cancel a window an individual purchase was already sold with; the right is now
        /// decided by the entitlement's own AccessFromUtc, so a purchase made under None or
        /// ImmediateWithWaiver is refused as <see cref="WindowElapsed"/> instead — on the merits.
        /// <para>
        /// Deliberately KEPT DEFINED, not deleted: the SPA (KAN-29) branches on the wire code
        /// <c>withdrawal_not_offered</c>, and removing it would be a breaking contract change. Its
        /// mapping in UsersController (409) stays too. Do not reuse this member for a new meaning.
        /// </para>
        /// </summary>
        WithdrawalNotOffered = 3,

        /// <summary>
        /// The cooling-off window has closed (UtcNow &gt;= AccessFromUtc) — access has already started,
        /// so the purchase is final. Also the fail-closed answer for an entitlement whose AccessFromUtc
        /// is NULL: a NULL cannot establish that we are INSIDE a window, and a wrongly-granted refund is
        /// not recoverable.
        /// </summary>
        WindowElapsed = 4,

        /// <summary>
        /// The provider refused/failed the refund. The entitlement is deliberately left ACTIVE — the
        /// buyer keeps what they paid for until the money actually moves.
        /// </summary>
        RefundFailed = 5
    }

    /// <summary>
    /// The wire-level, machine-readable codes for <see cref="WithdrawalOutcome"/>. Declared HERE rather
    /// than inline in the controller so the API contract, the service and the tests all quote one
    /// source — a renamed string then cannot silently break the SPA's branch on it.
    /// </summary>
    public static class WithdrawalCodes
    {
        public const string Withdrawn = "withdrawn";
        public const string EntitlementNotFound = "entitlement_not_found";
        public const string AlreadyWithdrawn = "entitlement_already_withdrawn";
        /// <summary>Reserved, no longer produced by the one-time path — see <see cref="WithdrawalOutcome.WithdrawalNotOffered"/>.</summary>
        public const string WithdrawalNotOffered = "withdrawal_not_offered";
        public const string WindowElapsed = "cooling_off_window_closed";
        public const string RefundFailed = "refund_failed";

        public static string For(WithdrawalOutcome outcome) => outcome switch
        {
            WithdrawalOutcome.Withdrawn => Withdrawn,
            WithdrawalOutcome.EntitlementNotFound => EntitlementNotFound,
            WithdrawalOutcome.AlreadyWithdrawn => AlreadyWithdrawn,
            WithdrawalOutcome.WithdrawalNotOffered => WithdrawalNotOffered,
            WithdrawalOutcome.WindowElapsed => WindowElapsed,
            WithdrawalOutcome.RefundFailed => RefundFailed,
            // Unreachable while the switch above is exhaustive; kept so a NEW outcome fails as a
            // generic refusal instead of throwing inside the endpoint (i.e. never a 500 again).
            _ => "withdrawal_refused"
        };
    }

    /// <summary>The result of a withdrawal attempt: the outcome, its wire code and, on success, when it happened.</summary>
    public class WithdrawalResult
    {
        public WithdrawalOutcome Outcome { get; }

        /// <summary>The entitlement the caller asked to withdraw from (echoed back for correlation).</summary>
        public Guid EntitlementId { get; }

        /// <summary>Set only when <see cref="Succeeded"/>; the timestamp written to Entitlement.WithdrawnAtUtc.</summary>
        public DateTime? WithdrawnAtUtc { get; }

        /// <summary>Human-readable detail for logs/UI. Never carries a payment reference.</summary>
        public string Message { get; }

        public WithdrawalResult(WithdrawalOutcome outcome, Guid entitlementId, string message, DateTime? withdrawnAtUtc = null)
        {
            Outcome = outcome;
            EntitlementId = entitlementId;
            Message = message;
            WithdrawnAtUtc = withdrawnAtUtc;
        }

        public bool Succeeded => Outcome == WithdrawalOutcome.Withdrawn;

        public string Code => WithdrawalCodes.For(Outcome);

        public static WithdrawalResult Ok(Guid entitlementId, DateTime withdrawnAtUtc) =>
            new(WithdrawalOutcome.Withdrawn, entitlementId, "Purchase withdrawn and refunded.", withdrawnAtUtc);

        public static WithdrawalResult Refused(WithdrawalOutcome outcome, Guid entitlementId, string message) =>
            new(outcome, entitlementId, message);
    }
}
