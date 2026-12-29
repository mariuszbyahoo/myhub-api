using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// One encrypted per-instance secret, keyed by a well-known <see cref="Name"/>
    /// (see InstanceSecretNames). Deploy-per-customer: this is where the CLIENT's own credentials live
    /// once they set them from the admin panel, instead of only in the operator's <c>deploy/.env</c>.
    ///
    /// <para>A dedicated table rather than another field on MyHubSettings: that row is serialized and
    /// returned wholesale by the admin settings endpoint, so a secret stored there would be one careless
    /// field addition away from being handed to the browser. Nothing reads this table except the secret
    /// store, and the store never exposes a value over HTTP.</para>
    ///
    /// <para><see cref="CipherText"/> is Data-Protection output, never plaintext. Its key ring lives on a
    /// mounted volume (compose: <c>dataprotection_keys:/keys</c>) — if that volume is lost, every value
    /// here becomes permanently undecryptable and the instance falls back to the env var.</para>
    /// </summary>
    public class InstanceSecret
    {
        public Guid Id { get; set; }

        /// <summary>The well-known secret name; UNIQUE. Also the Data Protection purpose string.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Protected (encrypted) value. NEVER a plaintext secret, and never returned over HTTP.</summary>
        public string CipherText { get; set; } = string.Empty;

        public DateTime UpdatedAtUtc { get; set; }

        /// <summary>
        /// Audit: which admin last wrote this. Deliberately a plain string and NOT a foreign key to
        /// MyHubUser — an FK would cascade, so deleting the admin account that once set the key would
        /// silently delete the client's OpenAI credential with it.
        /// </summary>
        public string? UpdatedByUserId { get; set; }
    }
}
