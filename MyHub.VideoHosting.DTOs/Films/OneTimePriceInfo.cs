namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>The active one-time price of a video, denormalised onto the film tile so the price shows
    /// via the films join (no per-tile Stripe fetch). Null when the video has no active one-time price.</summary>
    public class OneTimePriceInfo
    {
        /// <summary>Amount in the currency's minor unit (e.g. grosze). Immutable Stripe fact.</summary>
        public long Amount { get; set; }
        /// <summary>ISO currency (e.g. "pln").</summary>
        public string Currency { get; set; }
    }
}
