using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// The single answer to "what is the OpenAI API key for this instance". Precedence:
    /// the stored per-instance secret if present and decryptable, else the <c>OpenAI:ApiKey</c>
    /// configuration value (the <c>OPENAI_API_KEY</c> env var in deploy), else none.
    ///
    /// <para>Every consumer resolves through here — moderation AND translation. If only one of them did,
    /// an instance that set its key in the admin panel would moderate correctly while translation kept
    /// 401ing against the stale env key, silently and per-comment.</para>
    ///
    /// <para>Resolved PER CALL, not cached at construction: setting a key from the admin panel must take
    /// effect on the next comment, not on the next restart.</para>
    /// </summary>
    public interface IOpenAIKeyProvider
    {
        /// <summary>The resolved key, or null when neither source has one. Never throws.</summary>
        Task<string?> GetApiKeyAsync(CancellationToken ct = default);
    }
}
