using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Secrets
{
    /// <summary>
    /// <see cref="IInstanceSecretStore"/> over <see cref="IInstanceSecretRepository"/>, encrypting with
    /// ASP.NET Data Protection. One protector PER SECRET NAME (purpose string), so a ciphertext copied
    /// from one secret's row into another's cannot be decrypted there.
    ///
    /// <para>The key ring is persisted to the mounted <c>/keys</c> volume in Program.cs. If that volume
    /// is lost, a fresh ring is generated and every stored ciphertext becomes permanently
    /// undecryptable — which is why <see cref="GetAsync"/> degrades to "not configured" plus a warning
    /// instead of throwing: the alternative is a boot loop or a 500 on every comment, when the correct
    /// behaviour is to fall back to the env var and let the admin re-enter the key.</para>
    /// </summary>
    public class InstanceSecretStore : IInstanceSecretStore
    {
        // Namespaced so the purpose can never collide with another Data Protection consumer (Identity
        // cookies, upload tickets) that happens to share the raw secret name.
        private const string PurposePrefix = "MyHub.InstanceSecret.";

        private readonly IInstanceSecretRepository _repository;
        private readonly IDataProtectionProvider _protectionProvider;
        private readonly ILogger<InstanceSecretStore> _logger;

        public InstanceSecretStore(
            IInstanceSecretRepository repository,
            IDataProtectionProvider protectionProvider,
            ILogger<InstanceSecretStore> logger)
        {
            _repository = repository;
            _protectionProvider = protectionProvider;
            _logger = logger;
        }

        private IDataProtector Protector(string name) => _protectionProvider.CreateProtector(PurposePrefix + name);

        public async Task<string?> GetAsync(string name, CancellationToken ct = default)
        {
            var cipherText = await _repository.GetCipherTextAsync(name, ct);
            if (string.IsNullOrWhiteSpace(cipherText)) return null;

            try
            {
                return Protector(name).Unprotect(cipherText);
            }
            catch (Exception ex)
            {
                // Almost always a rotated/lost key ring. The secret NAME is safe to log; the value is not
                // available here anyway, and the exception carries only crypto framing, never plaintext.
                _logger.LogWarning(ex,
                    "[Secrets] stored secret {Name} could not be decrypted (key ring rotated or lost?) — treating it as not configured",
                    name);
                return null;
            }
        }

        public Task SetAsync(string name, string value, string? updatedByUserId, CancellationToken ct = default)
        {
            var cipherText = Protector(name).Protect(value);
            // Audited at INFO: who changed which secret, and never the value or any prefix of it.
            _logger.LogInformation("[Secrets] secret {Name} was updated by user {UserId}", name, updatedByUserId ?? "(unknown)");
            return _repository.UpsertAsync(name, cipherText, updatedByUserId, ct);
        }

        public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
        {
            var removed = await _repository.DeleteAsync(name, ct);
            if (removed) _logger.LogInformation("[Secrets] secret {Name} was cleared", name);
            return removed;
        }
    }
}
