using MyHub.VideoHosting.Contracts.Enums;
using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>A lifetime entitlement the current user owns (for the owned-content UI).</summary>
    public class EntitlementInfo
    {
        public Guid Id { get; set; }
        public ContentTargetType TargetType { get; set; }
        public Guid TargetId { get; set; }
        public string StripePriceId { get; set; }
        public DateTime GrantedAtUtc { get; set; }

        /// <summary>When access starts. In the future while the cooling-off window is still open, so the
        /// UI can show "unlocks on ..." instead of a broken play button.</summary>
        public DateTime? AccessFromUtc { get; set; }

        /// <summary>Set once the buyer withdrew; the entitlement no longer grants access but stays in the
        /// history. NULL = active.</summary>
        public DateTime? WithdrawnAtUtc { get; set; }

        /// <summary>
        /// Whether THIS purchase can still be withdrawn from — the answer the withdraw affordance must be
        /// gated on (KAN-41). DERIVED, get-only: it is not a column, nothing can set it, and it is
        /// computed by the very predicate the withdraw endpoint enforces
        /// (<see cref="CoolingOffPolicy.CanWithdraw"/>), so a true here means the API would honour a
        /// withdraw for this row.
        /// <para>
        /// ⚠ Do NOT use PublicConfigModel.WithdrawalAllowed for this. That is an OFFER-time hint about the
        /// instance's CURRENT mode, and an instance switched to None would hide the button from buyers who
        /// are still inside a window they legally bought into — the bug this field exists to remove.
        /// </para>
        /// <para>
        /// Evaluated at serialization time against DateTime.UtcNow, so it is a snapshot: a window can
        /// close while the page is open. The endpoint remains the authority — it re-decides on every
        /// request and refuses an elapsed window with <c>cooling_off_window_closed</c>.
        /// </para>
        /// </summary>
        public bool CanWithdraw => CoolingOffPolicy.CanWithdraw(AccessFromUtc, WithdrawnAtUtc, DateTime.UtcNow);
    }
}
