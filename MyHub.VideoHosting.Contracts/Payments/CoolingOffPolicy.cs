using MyHub.VideoHosting.DTOs.Settings;
using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// The ONE place that turns the per-instance cooling-off configuration into the concrete date an
    /// entitlement starts granting access. Kept dependency-free (no EF, no Stripe, no settings service)
    /// so the rule is unit-testable in isolation and cannot drift between the webhook and any later
    /// caller (the withdraw rebuild reuses it).
    /// </summary>
    public static class CoolingOffPolicy
    {
        /// <summary>Fallback window when the configured value is nonsensical (&lt;= 0). Matches the EU statutory 14 days.</summary>
        public const int DefaultCoolingOffDays = 14;

        /// <summary>
        /// The waiver text revision the backend currently expects. Recorded verbatim on the entitlement
        /// when the buyer waives, so a later text change stays distinguishable in the evidence trail.
        /// </summary>
        public const string CurrentWaiverVersion = "v1";

        /// <summary>
        /// Checkout-session metadata key carrying the buyer's immediate-delivery waiver consent
        /// ("true" = consented). CONTRACT with the SPA — the frontend ticket sends it; absence is
        /// tolerated (warning logged) so this part ships before the SPA does.
        /// </summary>
        public const string WaiverConsentMetadataKey = "myhub_waiver_consent";

        /// <summary>Checkout-session metadata key carrying the waiver text revision the buyer saw.</summary>
        public const string WaiverVersionMetadataKey = "myhub_waiver_version";

        /// <summary>
        /// When access starts for a one-time content purchase completed at <paramref name="nowUtc"/> by a
        /// buyer who gave NO waiver. DelayedAccess pushes it out by the configured window; every other
        /// mode unlocks immediately.
        /// <para>
        /// ⚠ Only correct for a purchase with no waiver consent. If the buyer waived, call the
        /// <see cref="ComputeAccessFromUtc(CoolingOffMode, int, DateTime, bool)"/> overload — a waiver
        /// overrides the mode (KAN-71).
        /// </para>
        /// </summary>
        public static DateTime ComputeAccessFromUtc(CoolingOffMode mode, int coolingOffDays, DateTime nowUtc) =>
            ComputeAccessFromUtc(mode, coolingOffDays, nowUtc, waiverAccepted: false);

        /// <summary>
        /// When access starts for a one-time content purchase, taking the buyer's PER-PURCHASE waiver into
        /// account (KAN-71).
        /// <para>
        /// A waiver is a property of the TRANSACTION, not of the instance: art. 16(m) lets an individual
        /// buyer trade their withdrawal right for immediate delivery, and they may do so whatever the
        /// instance's mode happens to be. So <paramref name="waiverAccepted"/> unlocks immediately and the
        /// mode only decides what happens WITHOUT one. Reading the mode first — the pre-KAN-71 behaviour —
        /// locked a waiving buyer on a DelayedAccess instance out of content they had paid for AND asked
        /// to receive at once, while still showing them a withdraw button.
        /// </para>
        /// </summary>
        /// <param name="mode">The instance's configured cooling-off mode.</param>
        /// <param name="coolingOffDays">The configured window, normalised before use.</param>
        /// <param name="nowUtc">Completion instant of the purchase.</param>
        /// <param name="waiverAccepted">
        /// Whether THIS buyer waived their withdrawal right at checkout. Explicit (no default) so that
        /// every caller in the grant path has to state which case it is holding.
        /// </param>
        public static DateTime ComputeAccessFromUtc(CoolingOffMode mode, int coolingOffDays, DateTime nowUtc, bool waiverAccepted) =>
            mode == CoolingOffMode.DelayedAccess && !waiverAccepted
                ? nowUtc.AddDays(NormalizeDays(coolingOffDays))
                : nowUtc;

        /// <summary>
        /// Whether a waiver given by THIS buyer is worth recording as legal evidence on the entitlement.
        /// True in every mode that offers a withdrawal right at all — recording consent on a None instance
        /// would fabricate a record of a right being given up that was never on offer, so it is excluded.
        /// </summary>
        public static bool RecordsWaiverEvidence(CoolingOffMode mode) => AllowsWithdrawal(mode);

        /// <summary>
        /// The effective window length. A zero/negative configured value would silently disable the
        /// cooling-off protection, so it is clamped back to the statutory default instead of trusted.
        /// </summary>
        public static int NormalizeDays(int coolingOffDays) =>
            coolingOffDays > 0 ? coolingOffDays : DefaultCoolingOffDays;

        /// <summary>
        /// Whether the mode OFFERS a withdrawal window to a buyer purchasing NOW — an offer-time hint for
        /// the purchase flow's copy and the admin panel, nothing more.
        /// <para>
        /// ⚠ NOT a permission for an EXISTING purchase, and never the thing that gates a withdraw button
        /// on something a buyer already owns (KAN-41). The mode is configuration and can be changed at any
        /// time; the right an individual purchase carries was fixed when it was made and lives on its own
        /// row. For that question — the only one the withdraw affordance may ask — use
        /// <see cref="CanWithdraw"/>, which is what the API itself enforces.
        /// </para>
        /// </summary>
        public static bool AllowsWithdrawal(CoolingOffMode mode) => mode != CoolingOffMode.None;

        /// <summary>
        /// THE withdrawal rule for a one-time purchase, decided from the ENTITLEMENT'S OWN dates and
        /// nothing else — no instance mode, no settings lookup (KAN-40). Lives here, beside the rule that
        /// wrote AccessFromUtc in the first place, so the enforcement path and every hint shown to a buyer
        /// read the same source and cannot drift apart (KAN-41).
        /// <para>
        /// Returns a NAMED case rather than a bool because the enforcement path has to tell the caller
        /// WHICH refusal it is (distinct HTTP status + wire code per case); a read-only hint just asks
        /// <see cref="CanWithdraw"/> instead.
        /// </para>
        /// </summary>
        /// <param name="accessFromUtc">When this purchase's access starts — the close of its window.</param>
        /// <param name="withdrawnAtUtc">Set once withdrawn; NULL = still active.</param>
        /// <param name="nowUtc">The instant to judge against (injected, so the rule stays testable).</param>
        public static WithdrawalEligibility EvaluateWithdrawal(DateTime? accessFromUtc, DateTime? withdrawnAtUtc, DateTime nowUtc)
        {
            // Ordered so the money-losing case is checked first: an already-withdrawn row must never be
            // reported as eligible, whatever its dates say, because acting on it would refund twice.
            if (withdrawnAtUtc.HasValue) return WithdrawalEligibility.AlreadyWithdrawn;

            // Fail CLOSED on a NULL: it cannot PROVE we are inside a window, and an unearned refund is not
            // recoverable. Matches the access resolver's treatment of the same NULL.
            if (!accessFromUtc.HasValue) return WithdrawalEligibility.WindowUnknown;

            // The window is open while access has not started — nothing has been consumed yet. Once it
            // starts the purchase is final.
            return nowUtc < accessFromUtc.Value
                ? WithdrawalEligibility.Eligible
                : WithdrawalEligibility.WindowElapsed;
        }

        /// <summary>
        /// Whether THIS purchase can still be withdrawn from right now — the yes/no form of
        /// <see cref="EvaluateWithdrawal"/>, for hints that only need the answer (the CanWithdraw field on
        /// the owned-content DTO). True here means the API would honour a withdraw for this row.
        /// </summary>
        public static bool CanWithdraw(DateTime? accessFromUtc, DateTime? withdrawnAtUtc, DateTime nowUtc) =>
            EvaluateWithdrawal(accessFromUtc, withdrawnAtUtc, nowUtc) == WithdrawalEligibility.Eligible;
    }

    /// <summary>
    /// Whether a one-time purchase still carries a withdrawal right, and if not, why. Deliberately
    /// SEPARATE from <see cref="WithdrawalOutcome"/>: this describes only what the entitlement's dates
    /// say, while WithdrawalOutcome also covers what happened downstream (ownership, the refund call).
    /// The service maps one onto the other.
    /// </summary>
    public enum WithdrawalEligibility
    {
        /// <summary>Inside the window and not yet withdrawn — a withdraw would be honoured.</summary>
        Eligible = 0,

        /// <summary>Already carries a WithdrawnAtUtc; withdrawing again would double-refund.</summary>
        AlreadyWithdrawn = 1,

        /// <summary>AccessFromUtc is NULL, so the window cannot be established. A data defect — refuse.</summary>
        WindowUnknown = 2,

        /// <summary>Access has started (UtcNow &gt;= AccessFromUtc); the purchase is final.</summary>
        WindowElapsed = 3
    }
}
