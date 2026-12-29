using MyHub.VideoHosting.Contracts.Enums;
using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// A lifetime, one-time-purchase grant of access to a video or a collection, independent of the
    /// subscription window. Login is required before purchase, so <see cref="UserId"/> is NOT NULL
    /// (no guest checkout / email-claim flow in the MVP).
    /// </summary>
    public class Entitlement
    {
        public Guid Id { get; set; }
        /// <summary>ASP.NET Identity user id of the owner (FK AspNetUsers). Required.</summary>
        public string UserId { get; set; }
        /// <summary>Whether this entitlement targets a single video or a whole collection.</summary>
        public ContentTargetType TargetType { get; set; }
        /// <summary>Video id (TargetType=Video) or collection id (TargetType=Collection).</summary>
        public Guid TargetId { get; set; }
        /// <summary>The Stripe price that was purchased.</summary>
        public string StripePriceId { get; set; }
        /// <summary>Vendor payment reference (Stripe PaymentIntent id) that granted this entitlement.</summary>
        public string PaymentReference { get; set; }
        public DateTime GrantedAtUtc { get; set; }

        /// <summary>
        /// When this entitlement STARTS granting access — the server-side cooling-off enforcement point.
        /// Equal to <see cref="GrantedAtUtc"/> in ImmediateWithWaiver/None mode, and GrantedAtUtc +
        /// CoolingOffDays in DelayedAccess mode. Nullable in the SCHEMA only (an additive
        /// migration cannot add a NOT NULL column to existing rows); every existing row was backfilled to
        /// GrantedAtUtc and every writer sets it, so a NULL means the row was written by something that
        /// bypassed the repository — the resolver treats it as NOT accessible rather than guessing.
        /// </summary>
        public DateTime? AccessFromUtc { get; set; }

        /// <summary>
        /// When the buyer exercised their withdrawal right. NULL = the entitlement is ACTIVE. Set (never
        /// deleted) so the purchase history survives and a legal re-purchase of the same target is still
        /// possible — the unique index that pins "one active entitlement per user/target" is filtered on
        /// this being NULL. Written by the withdraw path (a separate ticket), not here.
        /// </summary>
        public DateTime? WithdrawnAtUtc { get; set; }

        /// <summary>
        /// Waiver-consent evidence: when the buyer consented to immediate delivery and thereby waived the
        /// withdrawal right (EU digital-content exception). NULL when no waiver was given. Stored ON THE
        /// ROW rather than in a side table — the evidence is 1:1 with the entitlement, is written once in
        /// the same transaction as the grant, and is never queried independently, so a join table would
        /// add cost without adding anything.
        /// </summary>
        public DateTime? ConsentRecordedUtc { get; set; }

        /// <summary>The waiver text revision the buyer accepted (e.g. "v1"), so evidence stays meaningful
        /// after the wording changes. NULL when no waiver was given.</summary>
        public string? WaiverVersion { get; set; }
    }
}
