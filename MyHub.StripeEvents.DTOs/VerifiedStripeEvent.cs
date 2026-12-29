namespace MyHub.StripeEvents.DTOs
{
    /// <summary>
    /// A Stripe webhook event whose signature the mailbox has ALREADY verified (KAN-172). Replaces the raw
    /// <see cref="StripeEventDTO"/> on the bus: the mailbox now rejects unsigned / mis-signed / unparseable
    /// requests with a 400 at the edge, so only genuine Stripe events are ever published.
    ///
    /// TRUST BOUNDARY: the consumer does NOT re-verify this message. The bus is therefore trusted — RabbitMQ
    /// is reachable only on the compose-internal <c>backend</c> network (5672 is not published to the host).
    /// Re-verifying here would also re-impose Stripe's 300 s timestamp tolerance on every redelivery.
    /// </summary>
    // Wire names are frozen at their pre-rename value (the namespace was CreativeCookies.StripeEvents.DTOs).
    // The URN is in every published envelope and the exchange name is what the queues are bound to; a
    // namespace change must not move either, or an old API and a new mailbox stop seeing each other's messages.
    // Pinned by StripeEventWireNamesTests.
    [MassTransit.MessageUrn("CreativeCookies.StripeEvents.DTOs:VerifiedStripeEvent")]
    [MassTransit.EntityName("CreativeCookies.StripeEvents.DTOs:VerifiedStripeEvent")]
    public class VerifiedStripeEvent
    {
        /// <summary>The Stripe event id (<c>evt_...</c>) from the verified payload; the idempotency key.</summary>
        public string EventId { get; set; } = string.Empty;

        /// <summary>The Stripe event type, e.g. <c>checkout.session.completed</c>.</summary>
        public string Type { get; set; } = string.Empty;

        /// <summary>When Stripe created the event (UTC); <see cref="DateTime.MinValue"/> when absent.</summary>
        public DateTime CreatedUtc { get; set; }

        /// <summary>The connected account the event came from (Connect); null for platform/standalone events.</summary>
        public string? Account { get; set; }

        /// <summary>The verified event JSON exactly as Stripe sent it. Never logged and never e-mailed.</summary>
        public string PayloadJson { get; set; } = string.Empty;
    }
}
