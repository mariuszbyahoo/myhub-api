using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>
    /// Row-level access to the InstanceSecrets table. Deals in CIPHERTEXT only — protecting and
    /// unprotecting is the store's job (IInstanceSecretStore), so a plaintext secret never exists in
    /// the persistence layer and cannot be written unencrypted by mistake.
    /// </summary>
    public interface IInstanceSecretRepository
    {
        Task<string?> GetCipherTextAsync(string name, CancellationToken ct = default);

        /// <summary>Insert-or-replace by <paramref name="name"/>, stamping the audit columns.</summary>
        Task UpsertAsync(string name, string cipherText, string? updatedByUserId, CancellationToken ct = default);

        /// <summary>Returns false when no row existed (idempotent delete).</summary>
        Task<bool> DeleteAsync(string name, CancellationToken ct = default);
    }
}
