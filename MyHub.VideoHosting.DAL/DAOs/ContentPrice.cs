using MyHub.VideoHosting.Contracts.Enums;
using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// Maps a Stripe price to the content it unlocks (a video or a collection). Prices are not
    /// otherwise persisted locally; this row is what lets the one-time checkout webhook decide that a
    /// completed payment should grant an <see cref="Entitlement"/> (and to what), rather than seed a
    /// subscription.
    /// </summary>
    public class ContentPrice
    {
        public Guid Id { get; set; }
        public string StripePriceId { get; set; }
        public ContentTargetType TargetType { get; set; }
        /// <summary>Video id (TargetType=Video) or collection id (TargetType=Collection).</summary>
        public Guid TargetId { get; set; }
        public bool Active { get; set; }
        /// <summary>Amount in the currency's minor unit (e.g. grosze). A LOCAL RECORD of an IMMUTABLE Stripe
        /// fact — a price's unit_amount can never change (changing price = new price), so this cannot drift.
        /// Stored so tiles show the price via the films join, without a per-tile Stripe fetch. Nullable only
        /// for the one legacy row created before this column existed (backfilled by the migration).</summary>
        public long? UnitAmount { get; set; }
        /// <summary>ISO currency (e.g. "pln"). Same immutability as UnitAmount.</summary>
        public string? Currency { get; set; }
    }
}
