using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>
    /// Ciphertext in, ciphertext out — see <see cref="IInstanceSecretRepository"/>. One row per
    /// well-known name (UNIQUE index), so writes are an upsert rather than an append.
    /// </summary>
    public class InstanceSecretRepository : IInstanceSecretRepository
    {
        private readonly AppDbContext _context;

        public InstanceSecretRepository(AppDbContext context)
        {
            _context = context;
        }

        public Task<string?> GetCipherTextAsync(string name, CancellationToken ct = default) =>
            _context.InstanceSecrets.AsNoTracking()
                .Where(s => s.Name == name)
                .Select(s => s.CipherText)
                .FirstOrDefaultAsync(ct)!;

        public async Task UpsertAsync(string name, string cipherText, string? updatedByUserId, CancellationToken ct = default)
        {
            var row = await _context.InstanceSecrets.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (row == null)
            {
                row = new InstanceSecret { Id = Guid.NewGuid(), Name = name };
                _context.InstanceSecrets.Add(row);
            }

            row.CipherText = cipherText;
            row.UpdatedAtUtc = DateTime.UtcNow;
            row.UpdatedByUserId = updatedByUserId;

            await _context.SaveChangesAsync(ct);
        }

        public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
        {
            var row = await _context.InstanceSecrets.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (row == null) return false; // idempotent

            _context.InstanceSecrets.Remove(row);
            await _context.SaveChangesAsync(ct);
            return true;
        }
    }
}
