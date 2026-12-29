namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Per-deploy payment operating mode, selected from config. Determines which
    /// <see cref="IPaymentProvider"/> is active. Default is <see cref="None"/> so a deploy
    /// boots with zero payment configuration (content-only).
    /// </summary>
    public enum PaymentMode
    {
        /// <summary>Payments disabled — content-only deploy, no vendor config required.</summary>
        None = 0,
        /// <summary>Stripe Connect marketplace: per-creator connected account + platform application fee.</summary>
        Connect = 1,
        /// <summary>Single-merchant: the deploy owner's own plain Stripe account, no Connect, no platform fee.</summary>
        Standalone = 2
    }
}
