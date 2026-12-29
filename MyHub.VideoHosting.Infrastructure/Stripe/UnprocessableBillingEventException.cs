using System;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// Thrown by the Stripe webhook consumer when a billing-critical event CANNOT be processed
    /// safely and MUST NOT be guessed at (e.g. a paid checkout whose line-item price id could not be
    /// resolved, or a one-time purchase with no matching user). It deliberately escapes the consumer's
    /// catch-and-log so MassTransit faults the message to the endpoint's _error (dead-letter) queue —
    /// leaving it visible and re-queueable for investigation instead of silently producing a wrong
    /// billing outcome (an unwanted subscription, or a dropped entitlement = paid-no-access).
    /// </summary>
    public class UnprocessableBillingEventException : Exception
    {
        public UnprocessableBillingEventException(string message) : base(message) { }
    }
}
