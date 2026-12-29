using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Secrets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The encrypted per-instance secret store and the OpenAI key resolver that sits on it (BYO key,
    /// deploy-per-customer). Covers the round trip through IDataProtector, the resolver's
    /// stored-beats-env precedence, and the two degradation paths that MUST NOT throw — because the
    /// moderation seam above them fails open, and an exception here would turn "the key ring is gone"
    /// into "nobody can post a comment".
    /// </summary>
    public class InstanceSecretStoreTests
    {
        private const string Name = InstanceSecretNames.OpenAIApiKey;

        private static AppDbContext NewCtx() =>
            new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        // An ephemeral provider stands in for the real key ring. Two DIFFERENT instances model exactly
        // what a lost /keys volume does: ciphertext written by one cannot be read by the other.
        private static IDataProtectionProvider Ring() => DataProtectionProvider.Create(
            new System.IO.DirectoryInfo(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString())));

        private static InstanceSecretStore Store(AppDbContext ctx, IDataProtectionProvider ring) =>
            new(new InstanceSecretRepository(ctx), ring, NullLogger<InstanceSecretStore>.Instance);

        private static IConfiguration Config(string? envKey) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenAI:ApiKey"] = envKey })
            .Build();

        private static OpenAIKeyProvider Resolver(IConfiguration config, IInstanceSecretStore? store) =>
            new(config, NullLogger<OpenAIKeyProvider>.Instance, store);

        // ── round trip ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_stored_secret_round_trips_through_the_protector()
        {
            using var ctx = NewCtx();
            var store = Store(ctx, Ring());

            await store.SetAsync(Name, "sk-client-key", "admin-1");

            Assert.Equal("sk-client-key", await store.GetAsync(Name));
        }

        [Fact]
        public async Task What_lands_in_the_database_is_ciphertext_not_the_key()
        {
            using var ctx = NewCtx();
            await Store(ctx, Ring()).SetAsync(Name, "sk-client-key", "admin-1");

            var row = await ctx.InstanceSecrets.AsNoTracking().SingleAsync();

            Assert.NotEqual("sk-client-key", row.CipherText);
            Assert.DoesNotContain("sk-client-key", row.CipherText);
        }

        [Fact]
        public async Task A_write_records_who_changed_it_and_when()
        {
            using var ctx = NewCtx();
            var before = DateTime.UtcNow;

            await Store(ctx, Ring()).SetAsync(Name, "sk-client-key", "admin-42");

            var row = await ctx.InstanceSecrets.AsNoTracking().SingleAsync();
            Assert.Equal("admin-42", row.UpdatedByUserId);
            Assert.InRange(row.UpdatedAtUtc, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        }

        [Fact]
        public async Task Writing_twice_replaces_the_value_instead_of_adding_a_second_row()
        {
            // A duplicate row could shadow the live value depending on read order — the UNIQUE index
            // and the upsert are what stop that.
            using var ctx = NewCtx();
            var store = Store(ctx, Ring());

            await store.SetAsync(Name, "sk-first", "admin-1");
            await store.SetAsync(Name, "sk-second", "admin-2");

            Assert.Equal(1, await ctx.InstanceSecrets.CountAsync());
            Assert.Equal("sk-second", await store.GetAsync(Name));
        }

        [Fact]
        public async Task Delete_removes_the_secret_and_is_idempotent()
        {
            using var ctx = NewCtx();
            var store = Store(ctx, Ring());
            await store.SetAsync(Name, "sk-client-key", "admin-1");

            Assert.True(await store.DeleteAsync(Name));
            Assert.Null(await store.GetAsync(Name));
            Assert.False(await store.DeleteAsync(Name)); // second call: nothing to do, still no throw
        }

        [Fact]
        public async Task An_unset_secret_reads_as_null()
        {
            using var ctx = NewCtx();
            Assert.Null(await Store(ctx, Ring()).GetAsync(Name));
        }

        // ── degradation: a lost or rotated key ring ─────────────────────────────────

        [Fact]
        public async Task Undecryptable_ciphertext_degrades_to_not_configured_instead_of_throwing()
        {
            // Written with one key ring, read with another — i.e. the /keys volume was lost on redeploy.
            using var ctx = NewCtx();
            await Store(ctx, Ring()).SetAsync(Name, "sk-client-key", "admin-1");

            var afterRingLoss = Store(ctx, Ring());

            Assert.Null(await afterRingLoss.GetAsync(Name)); // no CryptographicException escapes
        }

        [Fact]
        public async Task After_ring_loss_the_resolver_falls_back_to_the_env_key()
        {
            // The whole point of degrading rather than throwing: the instance keeps moderating on the
            // operator's key until the client re-enters their own.
            using var ctx = NewCtx();
            await Store(ctx, Ring()).SetAsync(Name, "sk-client-key", "admin-1");

            var resolved = await Resolver(Config("sk-env-key"), Store(ctx, Ring())).GetApiKeyAsync();

            Assert.Equal("sk-env-key", resolved);
        }

        [Fact]
        public async Task A_store_that_throws_falls_back_to_the_env_key_rather_than_propagating()
        {
            var resolved = await Resolver(Config("sk-env-key"), new ThrowingStore()).GetApiKeyAsync();

            Assert.Equal("sk-env-key", resolved);
        }

        // ── resolver precedence ─────────────────────────────────────────────────────

        [Fact]
        public async Task The_stored_key_beats_the_env_key()
        {
            // The billing-critical case: the client set their own key, so their account must be the one
            // charged — not the operator's env key.
            using var ctx = NewCtx();
            var store = Store(ctx, Ring());
            await store.SetAsync(Name, "sk-client-key", "admin-1");

            Assert.Equal("sk-client-key", await Resolver(Config("sk-env-key"), store).GetApiKeyAsync());
        }

        [Fact]
        public async Task Without_a_stored_key_the_env_key_is_used()
        {
            // The showcase instance: stores nothing, keeps running on the operator's env var.
            using var ctx = NewCtx();

            Assert.Equal("sk-env-key", await Resolver(Config("sk-env-key"), Store(ctx, Ring())).GetApiKeyAsync());
        }

        [Fact]
        public async Task Deleting_the_stored_key_falls_back_to_the_env_key()
        {
            using var ctx = NewCtx();
            var store = Store(ctx, Ring());
            await store.SetAsync(Name, "sk-client-key", "admin-1");
            await store.DeleteAsync(Name);

            Assert.Equal("sk-env-key", await Resolver(Config("sk-env-key"), store).GetApiKeyAsync());
        }

        [Fact]
        public async Task Neither_source_resolves_to_no_key_at_all()
        {
            using var ctx = NewCtx();

            Assert.Null(await Resolver(Config(null), Store(ctx, Ring())).GetApiKeyAsync());
        }

        [Fact]
        public async Task A_blank_env_value_counts_as_no_key()
        {
            // OPENAI_API_KEY= in an .env file arrives as an empty string, not as absent. Returning "" here
            // would send an `Authorization: Bearer ` header and report the key as configured.
            using var ctx = NewCtx();

            Assert.Null(await Resolver(Config("   "), Store(ctx, Ring())).GetApiKeyAsync());
        }

        private sealed class ThrowingStore : IInstanceSecretStore
        {
            public Task<string?> GetAsync(string name, CancellationToken ct = default)
                => throw new InvalidOperationException("database unreachable");
            public Task SetAsync(string name, string value, string? updatedByUserId, CancellationToken ct = default)
                => Task.CompletedTask;
            public Task<bool> DeleteAsync(string name, CancellationToken ct = default)
                => Task.FromResult(false);
        }
    }
}
