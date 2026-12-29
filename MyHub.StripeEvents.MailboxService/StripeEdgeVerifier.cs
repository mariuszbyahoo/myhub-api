using MyHub.StripeEvents.DTOs;
using Stripe;
using System.Text.Json;

namespace MyHub.StripeEvents.MailboxService
{
    /// <summary>Why the mailbox refused a webhook request.</summary>
    public enum EdgeRejection
    {
        None = 0,
        /// <summary>No <c>Stripe-Signature</c> header (the weekly <c>1=1</c> probe).</summary>
        MissingSignature,
        /// <summary>The header did not verify against the signing secret (wrong secret, tampered body, stale timestamp).</summary>
        InvalidSignature,
        /// <summary>Signed correctly, but not a Stripe event envelope (not JSON / no id / no type).</summary>
        UnparseableBody
    }

    /// <summary>
    /// Edge verification of an incoming Stripe webhook (KAN-172). Signature check is delegated to Stripe.net's
    /// <see cref="EventUtility.ValidateSignature(string, string, string, long, long)"/> — signature ONLY, no
    /// API-version check — so a valid event is never rejected here just because its endpoint's API version
    /// differs from the SDK's pinned one. That library check already uses <c>t + "." + body</c>, accepts every
    /// <c>v1=</c> entry (secret rotation), ignores <c>v0</c>, compares in constant time and enforces the
    /// timestamp tolerance.
    /// </summary>
    public static class StripeEdgeVerifier
    {
        /// <summary>Stripe's own default: a signature older (or newer) than this is a replay.</summary>
        public const long ToleranceSeconds = 300;

        public static EdgeRejection Verify(string payload, string? signatureHeader, string secret, DateTimeOffset utcNow, out VerifiedStripeEvent? verified)
        {
            verified = null;
            if (string.IsNullOrWhiteSpace(signatureHeader))
                return EdgeRejection.MissingSignature;

            try
            {
                EventUtility.ValidateSignature(payload, signatureHeader, secret, ToleranceSeconds, utcNow.ToUnixTimeSeconds());
            }
            catch (Exception)
            {
                // StripeException for a bad / stale / malformed header; anything else the library throws on a
                // garbage header is the same verdict. Never retried by Stripe-side logic we control, never logged
                // with the header value.
                return EdgeRejection.InvalidSignature;
            }

            verified = TryReadEnvelope(payload);
            return verified == null ? EdgeRejection.UnparseableBody : EdgeRejection.None;
        }

        // Only the envelope fields the consumer routes on; the payload itself travels verbatim.
        private static VerifiedStripeEvent? TryReadEnvelope(string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                var id = ReadString(root, "id");
                var type = ReadString(root, "type");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(type)) return null;

                var created = root.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                    : DateTime.MinValue;

                return new VerifiedStripeEvent
                {
                    EventId = id,
                    Type = type,
                    CreatedUtc = created,
                    Account = ReadString(root, "account"),
                    PayloadJson = payload
                };
            }
            catch (JsonException)
            {
                return null;
            }
            catch (ArgumentOutOfRangeException)
            {
                // A "created" outside the DateTimeOffset range: not something Stripe sends.
                return null;
            }
        }

        private static string? ReadString(JsonElement root, string name) =>
            root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
