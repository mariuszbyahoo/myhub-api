using System;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// A Stripe message that can never be processed, whatever the number of attempts (KAN-172): a legacy
    /// message whose signature does not verify (the scanner's <c>1=1</c> probe: no signature header at all),
    /// or a payload that is not a Stripe event. NON-RETRYABLE and NOT a billing failure: the consumer logs it
    /// and ACKS, so it never reaches the error queue and never e-mails the operator. The retry policy ignores
    /// it as well, as defence in depth should it ever escape the consumer.
    /// </summary>
    public class StripeEventRejectedException : Exception
    {
        public StripeEventRejectedException(string message, Exception? inner = null) : base(message, inner) { }
    }
}
