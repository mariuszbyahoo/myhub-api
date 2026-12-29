using MyHub.VideoHosting.Contracts.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Secrets
{
    /// <summary>
    /// The one place that answers "what is the OpenAI API key for this instance": stored per-instance
    /// secret first, <c>OpenAI:ApiKey</c> configuration second, none last.
    ///
    /// <para>Stored beats env so a client who sets their own key in the admin panel actually gets billed
    /// on their own account, while the showcase instance — which stores nothing — keeps running on the
    /// operator's env var untouched. Clearing the stored key therefore falls straight back to env.</para>
    ///
    /// <para>Never throws: any failure reading the store degrades to the configuration value. Moderation
    /// fails open by design (KAN-13), and a store hiccup must not turn into a 500 on posting a comment.</para>
    /// </summary>
    public class OpenAIKeyProvider : IOpenAIKeyProvider
    {
        private readonly IInstanceSecretStore? _store;
        private readonly IConfiguration _config;
        private readonly ILogger<OpenAIKeyProvider> _logger;

        /// <summary>
        /// <paramref name="store"/> is optional so unit tests can exercise the env-only path without a
        /// database; in the app DI always supplies it.
        /// </summary>
        public OpenAIKeyProvider(IConfiguration config, ILogger<OpenAIKeyProvider> logger, IInstanceSecretStore? store = null)
        {
            _config = config;
            _logger = logger;
            _store = store;
        }

        public async Task<string?> GetApiKeyAsync(CancellationToken ct = default)
        {
            if (_store != null)
            {
                try
                {
                    var stored = await _store.GetAsync(InstanceSecretNames.OpenAIApiKey, ct);
                    if (!string.IsNullOrWhiteSpace(stored)) return stored;
                }
                catch (Exception ex)
                {
                    // The store already swallows decryption failures; this covers the transport underneath
                    // it (DB unreachable). Falling back to env is strictly better than failing the call.
                    _logger.LogWarning(ex, "[Secrets] could not read the stored OpenAI key — falling back to configuration");
                }
            }

            var fromConfig = _config["OpenAI:ApiKey"];
            return string.IsNullOrWhiteSpace(fromConfig) ? null : fromConfig;
        }
    }
}
