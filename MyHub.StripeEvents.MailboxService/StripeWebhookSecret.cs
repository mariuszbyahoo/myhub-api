namespace MyHub.StripeEvents.MailboxService
{
    /// <summary>
    /// The Stripe webhook signing secret the mailbox verifies against (KAN-172). Same keys, same environment
    /// rule as the API (Infrastructure ServiceCollectionExtension): <c>StripeSecretWebhookSigningKey</c> in
    /// Production, <c>StripeTestWebhookSigningKey</c> otherwise. In compose both services read it from the one
    /// <c>STRIPE_WEBHOOK_SIGNING_KEY</c> variable.
    ///
    /// Unlike the RabbitMQ settings a missing key does NOT stop the service: a content-only instance
    /// (PaymentMode=None) has no key at all. The mailbox fails CLOSED instead — every webhook gets a 503, so
    /// Stripe keeps retrying (up to 3 days) and nothing unverified is ever published.
    /// SECURITY: the value is never logged; only the key name is.
    /// </summary>
    public sealed class StripeWebhookSecret
    {
        public const string ProductionKey = "StripeSecretWebhookSigningKey";
        public const string NonProductionKey = "StripeTestWebhookSigningKey";

        /// <summary>The configured secret, or null when missing/blank.</summary>
        public string? Value { get; }

        /// <summary>The configuration key the value was (or should have been) read from.</summary>
        public string KeyName { get; }

        public bool IsConfigured => Value != null;

        public StripeWebhookSecret(string? value, string keyName)
        {
            Value = string.IsNullOrWhiteSpace(value) ? null : value;
            KeyName = keyName;
        }

        public static StripeWebhookSecret Read(Func<string, string?> read, bool isProduction)
        {
            var key = isProduction ? ProductionKey : NonProductionKey;
            return new StripeWebhookSecret(read(key), key);
        }
    }
}
