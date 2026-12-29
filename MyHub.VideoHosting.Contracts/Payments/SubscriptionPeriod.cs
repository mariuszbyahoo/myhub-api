using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Vendor-neutral current billing period of a subscription. Stripe/dahlia sources this from the
    /// subscription ITEM (subscription.items.data[].current_period_start/end) — dahlia removed
    /// current_period_* from the Subscription object and it was never stable on the invoice line.
    /// Used to write/extend subscription-access dates for renewals and for self-healing reconciliation.
    /// </summary>
    public class SubscriptionPeriod
    {
        public string SubscriptionId { get; set; } = string.Empty;
        public DateTime CurrentPeriodStart { get; set; }
        public DateTime CurrentPeriodEnd { get; set; }
    }
}
