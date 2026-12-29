using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This Stripe event has been claimed / processed by this instance." The payment consumer's single
    /// idempotency gate (KAN-103), replacing reliance on the six per-branch guards, which stay in place as
    /// defence in depth.
    ///
    /// <para>
    /// <see cref="StripeEventId"/> is the PRIMARY KEY, so two concurrent deliveries of the same event race
    /// at the DB and exactly one insert wins.
    /// </para>
    /// <para>
    /// A row is written as a CLAIM before processing (<see cref="ProcessedUtc"/> null) and completed after.
    /// Recording it as processed up front would turn any failure between the insert and the end of
    /// processing — a transient DB error, a pod killed mid-event — into a silently acked, lost event: the
    /// redelivery would be discarded as a duplicate. A failed attempt releases its claim; a crashed one
    /// leaves a claim that goes stale and is taken over.
    /// </para>
    /// </summary>
    public class ProcessedStripeEvent
    {
        /// <summary>Stripe's event id (<c>evt_...</c>). Primary key.</summary>
        public string StripeEventId { get; set; } = string.Empty;

        /// <summary>Stripe event type (e.g. <c>checkout.session.completed</c>), for diagnostics.</summary>
        public string? RawType { get; set; }

        /// <summary>When the current claim was taken. Concurrency token for the stale-claim takeover.</summary>
        public DateTime ClaimedUtc { get; set; }

        /// <summary>When processing completed. NULL while the claim is still in flight.</summary>
        public DateTime? ProcessedUtc { get; set; }
    }
}
