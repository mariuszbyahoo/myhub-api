using System;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// Thrown by the Stripe webhook consumer when another delivery of the SAME Stripe event holds a fresh,
    /// unfinished idempotency claim. Deliberately TRANSIENT (not ignored by the retry policy): the retry
    /// either finds the event processed (and acks it as a duplicate) or finds the claim released after a
    /// failure (and processes it). Acking instead would lose the event whenever the other delivery fails.
    /// </summary>
    public class StripeEventInFlightException : Exception
    {
        public StripeEventInFlightException(string stripeEventId)
            : base($"Stripe event {stripeEventId} is being processed by another delivery; retrying later.") { }
    }
}
