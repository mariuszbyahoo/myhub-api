using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.StripeEvents.DTOs
{
    /// <summary>
    /// LEGACY (pre-KAN-172) raw webhook message: the unverified body plus the <c>Stripe-Signature</c> header.
    /// The mailbox no longer publishes it (see <see cref="VerifiedStripeEvent"/>); the consumer keeps handling
    /// it only for messages still queued across the deploy, and treats a signature or parse failure on it as
    /// non-retryable (log + ack).
    /// </summary>
    // Wire names are frozen at their pre-rename value (the namespace was CreativeCookies.StripeEvents.DTOs).
    // The URN is in every published envelope and the exchange name is what the queues are bound to; a
    // namespace change must not move either, or an old API and a new mailbox stop seeing each other's messages.
    // Pinned by StripeEventWireNamesTests.
    [MassTransit.MessageUrn("CreativeCookies.StripeEvents.DTOs:StripeEventDTO")]
    [MassTransit.EntityName("CreativeCookies.StripeEvents.DTOs:StripeEventDTO")]
    public class StripeEventDTO
    {
        public string StripeSignature { get; set; }
        public string JsonRequestBody { get; set; }

        /// <summary>
        /// The Stripe event id (<c>evt_...</c>) as read by the mailbox from the UNVERIFIED payload. A
        /// correlation hint only: the consumer deduplicates on the id it reads from the signature-verified
        /// event, and cross-checks this one against it. Null on messages published by an older mailbox
        /// build — the consumer must keep processing those.
        /// </summary>
        public string? StripeEventId { get; set; }
    }
}
