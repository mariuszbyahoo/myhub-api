namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>The language an invoice mail is written in, carried from the checkout to the (later) invoice event.</summary>
    public static class InvoiceLanguage
    {
        /// <summary>
        /// Checkout-session and subscription metadata key holding the language (ISO 639-1) the buyer used at checkout.
        /// Absent when the request named none, and on subscriptions created before this key existed.
        /// </summary>
        public const string MetadataKey = "myhub_language";
    }
}
