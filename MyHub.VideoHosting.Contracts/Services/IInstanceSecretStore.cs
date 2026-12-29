using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// Well-known names of the per-instance secrets. The name doubles as the Data Protection purpose
    /// string, so renaming one makes its stored ciphertext undecryptable — treat these as permanent.
    /// </summary>
    public static class InstanceSecretNames
    {
        /// <summary>The client's own OpenAI API key (moderation + translation). Mirrors the
        /// <c>OpenAI:ApiKey</c> configuration key it falls back to, so the two are obviously the same thing.</summary>
        public const string OpenAIApiKey = "OpenAI:ApiKey";
    }

    /// <summary>
    /// Per-instance secrets, encrypted at rest. Deploy-per-customer means the CLIENT owns credentials
    /// like their OpenAI key and must be able to set them from the admin panel instead of asking the
    /// operator to SSH in and edit <c>deploy/.env</c>.
    ///
    /// <para>Deliberately NOT part of MyHubSettingsModel/SettingsJson: that model is returned wholesale
    /// by the admin settings endpoint, so a future field addition there would leak a secret by accident.
    /// A separate table with a WRITE-ONLY API makes that leak structurally impossible — nothing in this
    /// interface hands a stored value to a caller except the resolver that needs it to call the provider.</para>
    ///
    /// <para>Implementations MUST NOT throw on read: a missing Data Protection key ring or a value that
    /// fails to unprotect degrades to <c>null</c> ("not configured") plus a warning, because moderation
    /// fails open (KAN-13) and a throw here would take down commenting instead.</para>
    /// </summary>
    public interface IInstanceSecretStore
    {
        /// <summary>The decrypted secret, or null when absent OR undecryptable. Never throws.</summary>
        Task<string?> GetAsync(string name, CancellationToken ct = default);

        /// <summary>Encrypts and upserts the secret, stamping who changed it and when.</summary>
        Task SetAsync(string name, string value, string? updatedByUserId, CancellationToken ct = default);

        /// <summary>Removes the stored secret. Returns false when there was nothing to remove (idempotent).</summary>
        Task<bool> DeleteAsync(string name, CancellationToken ct = default);
    }
}
