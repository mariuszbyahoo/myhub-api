using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories.OAuth;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // ClientStore holds the REAL OAuth client + PKCE S256 validation (over AppDbContext). These drive it
    // over EF InMemory: client lookup, redirect-uri registration (case-insensitive client_id), and the
    // full S256 verifier<->challenge check including every rejection branch (unknown code, wrong client,
    // expired, mismatched verifier, unsupported method, missing verifier).
    public class ClientStoreTests
    {
        private static readonly Guid ClientId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";

        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        // Mirrors ClientStore's own S256 transform so tests seed a genuinely matching challenge.
        private static string S256(string verifier)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(verifier)))
                .Replace('+', '-').Replace('/', '_').Replace("=", "");
        }

        private static async Task SeedClient(AppDbContext db)
        {
            db.OAuthClients.Add(new OAuthClient
            {
                Id = ClientId,
                ClientSecret = "secret",
                RedirectUri = RedirectUri,
                AllowedScopes = new List<AllowedScope>
                {
                    new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientId }
                }
            });
            await db.SaveChangesAsync();
        }

        private static async Task SeedCode(AppDbContext db, string code, string challenge,
            string method = "S256", string? clientId = null, DateTime? expiration = null)
        {
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(),
                Code = code,
                ClientId = clientId ?? ClientId.ToString(),
                UserId = Guid.NewGuid().ToString(),
                RedirectUri = RedirectUri,
                CodeChallenge = challenge,
                CodeChallengeMethod = method,
                Expiration = expiration ?? DateTime.UtcNow.AddMinutes(1)
            });
            await db.SaveChangesAsync();
        }

        // ---- FindByClientIdAsync ----------------------------------------------------------------

        [Fact]
        public async Task FindByClientId_returns_the_client_with_its_scopes()
        {
            var db = NewDb(); await SeedClient(db);
            var dto = await new ClientStore(db).FindByClientIdAsync(ClientId);

            Assert.NotNull(dto);
            Assert.Equal(ClientId, dto!.Id);
            Assert.Equal(RedirectUri, dto.RedirectUri);
            Assert.Contains(dto.AllowedScopes, s => s.Scope == "openid");
        }

        [Fact]
        public async Task FindByClientId_returns_null_for_an_unknown_client()
        {
            var db = NewDb(); await SeedClient(db);
            Assert.Null(await new ClientStore(db).FindByClientIdAsync(Guid.NewGuid()));
        }

        // ---- IsRedirectUriPresentInDatabase -----------------------------------------------------

        [Fact]
        public async Task RedirectUri_presence_is_reported()
        {
            var db = NewDb(); await SeedClient(db);
            var store = new ClientStore(db);
            Assert.True(await store.IsRedirectUriPresentInDatabase(RedirectUri));
            Assert.False(await store.IsRedirectUriPresentInDatabase("https://evil.example/cb"));
        }

        // ---- WasRedirectUriRegisteredToClient ---------------------------------------------------

        [Fact]
        public async Task RedirectUri_registered_to_client_true_for_matching_pair()
        {
            var db = NewDb(); await SeedClient(db);
            Assert.True(await new ClientStore(db).WasRedirectUriRegisteredToClient(RedirectUri, ClientId.ToString()));
        }

        [Fact]
        public async Task RedirectUri_registered_to_client_is_client_id_case_insensitive()
        {
            var db = NewDb(); await SeedClient(db);
            // Uppercased client_id must still resolve (Guid.TryParse normalizes case) - root cause #1.
            Assert.True(await new ClientStore(db).WasRedirectUriRegisteredToClient(RedirectUri, ClientId.ToString().ToUpperInvariant()));
        }

        [Fact]
        public async Task RedirectUri_registered_to_client_false_for_wrong_uri()
        {
            var db = NewDb(); await SeedClient(db);
            Assert.False(await new ClientStore(db).WasRedirectUriRegisteredToClient("https://evil.example/cb", ClientId.ToString()));
        }

        [Fact]
        public async Task RedirectUri_registered_to_client_false_for_unknown_client()
        {
            var db = NewDb(); await SeedClient(db);
            Assert.False(await new ClientStore(db).WasRedirectUriRegisteredToClient(RedirectUri, Guid.NewGuid().ToString()));
        }

        [Fact]
        public async Task RedirectUri_registered_to_client_false_for_unparseable_client_id()
        {
            var db = NewDb(); await SeedClient(db);
            Assert.False(await new ClientStore(db).WasRedirectUriRegisteredToClient(RedirectUri, "not-a-guid"));
        }

        // ---- IsCodeWithVerifierValid (PKCE S256) ------------------------------------------------

        [Fact]
        public async Task Pkce_valid_verifier_matching_the_challenge_returns_null()
        {
            const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "the-code", S256(verifier));

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier, "the-code", ClientId.ToString());
            Assert.Null(result); // null == accepted
        }

        [Fact]
        public async Task Pkce_valid_verifier_is_client_id_case_insensitive()
        {
            const string verifier = "verifier-value-1234567890-abcdefghijklmnop";
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "code2", S256(verifier));

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier, "code2", ClientId.ToString().ToUpperInvariant());
            Assert.Null(result);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Pkce_missing_verifier_is_InvalidRequest(string? verifier)
        {
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "code3", S256("whatever-verifier-here-1234567890abcdef"));

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier!, "code3", ClientId.ToString());
            Assert.Equal(OAuthErrorResponse.InvalidRequest, result);
        }

        [Fact]
        public async Task Pkce_unknown_code_is_InvalidGrant()
        {
            // Unknown covers already-redeemed: codes are deleted on redemption (RFC 6749 §4.1.2, §5.2).
            var db = NewDb(); await SeedClient(db);
            var result = await new ClientStore(db).IsCodeWithVerifierValid("some-verifier-value-1234567890abcdef", "no-such-code", ClientId.ToString());
            Assert.Equal(OAuthErrorResponse.InvalidGrant, result);
        }

        [Fact]
        public async Task Pkce_wrong_client_id_for_the_code_is_InvalidRequest()
        {
            const string verifier = "verifier-value-1234567890-abcdefghijklmnop";
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "code4", S256(verifier));

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier, "code4", Guid.NewGuid().ToString());
            Assert.Equal(OAuthErrorResponse.InvalidRequest, result);
        }

        [Fact]
        public async Task Pkce_expired_code_is_InvalidGrant()
        {
            const string verifier = "verifier-value-1234567890-abcdefghijklmnop";
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "code5", S256(verifier), expiration: DateTime.UtcNow.AddMinutes(-1));

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier, "code5", ClientId.ToString());
            Assert.Equal(OAuthErrorResponse.InvalidGrant, result);
        }

        [Fact]
        public async Task Pkce_mismatched_verifier_is_InvalidGrant()
        {
            var db = NewDb(); await SeedClient(db);
            await SeedCode(db, "code6", S256("the-真-verifier-1234567890abcdefghij"));

            var result = await new ClientStore(db).IsCodeWithVerifierValid("a-DIFFERENT-verifier-1234567890abcdef", "code6", ClientId.ToString());
            Assert.Equal(OAuthErrorResponse.InvalidGrant, result);
        }

        [Fact]
        public async Task Pkce_non_s256_method_is_InvalidRequest()
        {
            const string verifier = "verifier-value-1234567890-abcdefghijklmnop";
            var db = NewDb(); await SeedClient(db);
            // "plain" is intentionally unsupported by ClientStore.
            await SeedCode(db, "code7", verifier, method: "plain");

            var result = await new ClientStore(db).IsCodeWithVerifierValid(verifier, "code7", ClientId.ToString());
            Assert.Equal(OAuthErrorResponse.InvalidRequest, result);
        }
    }
}
