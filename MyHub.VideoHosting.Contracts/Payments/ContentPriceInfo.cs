using MyHub.VideoHosting.Contracts.Enums;
using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>Vendor-neutral projection of a ContentPrice row (a Stripe price -> content mapping).</summary>
    public class ContentPriceInfo
    {
        public Guid Id { get; set; }
        public string StripePriceId { get; set; }
        public ContentTargetType TargetType { get; set; }
        public Guid TargetId { get; set; }
        public bool Active { get; set; }
        // Enriched from Stripe so the client can show the price (e.g. the zł amount on a premium tile).
        public long? UnitAmount { get; set; }
        public string Currency { get; set; }
    }
}
