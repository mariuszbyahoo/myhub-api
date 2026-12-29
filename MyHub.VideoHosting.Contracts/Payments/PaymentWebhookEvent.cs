using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>Vendor-neutral classification of a payment webhook event.</summary>
    public enum PaymentEventType
    {
        Unknown = 0,
        /// <summary>A recognised event we deliberately do not act on (e.g. Stripe's dahlia
        /// invoice_payment.paid / invoice.paid, which duplicate invoice.payment_succeeded). Classified
        /// explicitly so it is a clean no-op rather than a noisy "unexpected type" warning.</summary>
        Ignored,
        /// <summary>Recurring renewal succeeded — grant/extend access (Stripe: invoice.payment_succeeded).</summary>
        SubscriptionRenewed,
        /// <summary>Checkout completed — cooling-off order / immediate access (Stripe: checkout.session.completed).</summary>
        CheckoutCompleted,
        /// <summary>A charge was refunded — revoke access (Stripe: charge.refunded).</summary>
        PaymentRefunded,
        /// <summary>Catalog product created/updated — mirror the subscription plan.</summary>
        ProductUpserted,
        /// <summary>Catalog product deleted — remove the subscription plan.</summary>
        ProductDeleted,
        /// <summary>Connected account updated (Connect only) — persist the account id.</summary>
        ConnectAccountUpdated
    }

    /// <summary>
    /// One event as the vendor's API lists it (reconciliation, KAN-172): enough to check the idempotency
    /// table without projecting, plus the verbatim JSON to project through
    /// <see cref="IPaymentProvider.ParseVerifiedWebhook"/> when it turns out to be unprocessed.
    /// </summary>
    public class PaymentEventEnvelope
    {
        public string EventId { get; set; } = string.Empty;
        public string RawType { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; }
        public string PayloadJson { get; set; } = string.Empty;
    }

    /// <summary>
    /// Vendor-neutral projection of a verified payment webhook event. Carries only the fields the
    /// app's orchestration needs, so consumers never touch vendor SDK types.
    /// </summary>
    public class PaymentWebhookEvent
    {
        public PaymentEventType Type { get; set; } = PaymentEventType.Unknown;
        public string? RawType { get; set; }

        /// <summary>
        /// The vendor's own event id (Stripe: <c>evt_...</c>), read from the VERIFIED payload. The
        /// consumer's idempotency key; null when the vendor supplied none, in which case the consumer
        /// falls back to its per-branch guards.
        /// </summary>
        public string? EventId { get; set; }

        /// <summary>Source account id on the event (Connect); null for platform/standalone events.</summary>
        public string? AccountId { get; set; }

        public string? CustomerId { get; set; }
        public string? Currency { get; set; }

        // Checkout (session) fields
        public string? SessionMode { get; set; }   // "payment" | "subscription"
        /// <summary>The checkout's total; for a refund, the refunded charge's amount (Stripe: charge.amount).</summary>
        public long? AmountTotal { get; set; }
        /// <summary>Vendor payment reference (Stripe: the PaymentIntent id), from the checkout session or the
        /// refunded charge. Matches Entitlement.PaymentReference for a one-off purchase.</summary>
        public string? PaymentReference { get; set; }

        // Refund (charge) fields
        /// <summary>How much of the charge has been refunded so far (Stripe: charge.amount_refunded).</summary>
        public long? AmountRefunded { get; set; }
        /// <summary>True only when the charge is refunded in full (Stripe: charge.refunded).</summary>
        public bool? Refunded { get; set; }
        /// <summary>
        /// The Stripe price id of the checkout's first line item. Lets the consumer distinguish a
        /// one-time CONTENT purchase (a price mapped to a ContentPrice) from the cooling-off
        /// subscription order (which uses inline price_data). Null when not resolvable.
        /// </summary>
        public string? LineItemPriceId { get; set; }
        /// <summary>
        /// The checkout session's metadata, or a renewal invoice's subscription metadata, verbatim. Both may carry the
        /// buyer's language (<see cref="InvoiceLanguage"/>). A session also carries the cooling-off waiver evidence the SPA
        /// attached at checkout (see CoolingOffPolicy.WaiverConsentMetadataKey /
        /// WaiverVersionMetadataKey). Empty — never null — when the vendor sent none.
        /// </summary>
        public IReadOnlyDictionary<string, string> Metadata { get; set; } = new Dictionary<string, string>();

        // Invoice (renewal) fields
        public long? AmountPaid { get; set; }
        public DateTime? PeriodStart { get; set; }
        public DateTime? PeriodEnd { get; set; }
        /// <summary>
        /// The subscription this renewal invoice belongs to. Under Stripe's dahlia model the current
        /// billing period no longer lives on the invoice line reliably — it moved to the subscription
        /// ITEM (subscription.items.data[].current_period_*). The consumer uses this id to resolve the
        /// authoritative period from the subscription itself. Null for non-subscription invoices.
        /// </summary>
        public string? SubscriptionId { get; set; }

        // Product fields
        public string? ProductId { get; set; }
        public string? ProductName { get; set; }
        public string? ProductDescription { get; set; }
    }
}
