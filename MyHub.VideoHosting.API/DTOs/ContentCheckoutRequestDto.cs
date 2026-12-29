namespace MyHub.VideoHosting.API.DTOs
{
    /// <summary>Request to start a one-time content-purchase checkout for a specific Stripe price.</summary>
    public class ContentCheckoutRequestDto
    {
        public string PriceId { get; set; }

        /// <summary>
        /// The buyer explicitly consented to immediate delivery and thereby waived their statutory
        /// withdrawal right (only meaningful in CoolingOffMode.ImmediateWithWaiver). Default FALSE —
        /// silence is never consent. Carried into the checkout session's metadata and recorded as
        /// evidence on the entitlement by the webhook. The SPA sends this once the frontend ticket lands;
        /// until then it is simply absent and no waiver is recorded.
        /// </summary>
        public bool WaiverAccepted { get; set; } = false;
    }
}
