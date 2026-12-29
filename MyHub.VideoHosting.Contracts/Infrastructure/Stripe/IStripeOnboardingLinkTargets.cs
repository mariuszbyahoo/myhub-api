namespace MyHub.VideoHosting.Contracts.Infrastructure.Stripe
{
    /// <summary>
    /// Where Stripe Connect sends the admin back to (RR-API-20). Implemented by the API's account link builder,
    /// which owns the SPA routes; Infrastructure cannot reference the API project directly.
    /// </summary>
    public interface IStripeOnboardingLinkTargets
    {
        /// <summary>Absolute URL for the AccountLink <c>refresh_url</c> (an expired or already-used onboarding link).</summary>
        string RefreshUrl { get; }
    }
}
