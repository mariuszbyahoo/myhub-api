using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories.OAuth;
using MyHub.VideoHosting.Services.OAuth;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // OAuthClientService is a pass-through over IClientStore. Wired to the REAL ClientStore + EF InMemory it
    // confirms each of the four delegations actually reaches the store and returns its result unchanged.
    public class OAuthClientServiceTests
    {
        private static readonly Guid ClientId = Guid.Parse("22222222-3333-4444-5555-666666666666");
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";

        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static OAuthClientService NewService(AppDbContext db) => new(new ClientStore(db));

        private static string S256(string verifier)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(verifier)))
                .Replace('+', '-').Replace('/', '_').Replace("=", "");
        }

        private static async Task Seed(AppDbContext db, string? code = null, string? challenge = null)
        {
            db.OAuthClients.Add(new OAuthClient
            {
                Id = ClientId, ClientSecret = "s", RedirectUri = RedirectUri,
                AllowedScopes = new List<AllowedScope> { new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientId } }
            });
            if (code != null)
            {
                db.AuthorizationCodes.Add(new AuthorizationCode
                {
                    Id = Guid.NewGuid(), Code = code, ClientId = ClientId.ToString(), UserId = Guid.NewGuid().ToString(),
                    RedirectUri = RedirectUri, CodeChallenge = challenge!, CodeChallengeMethod = "S256",
                    Expiration = DateTime.UtcNow.AddMinutes(1)
                });
            }
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task FindByClientId_delegates_to_the_store()
        {
            var db = NewDb(); await Seed(db);
            var dto = await NewService(db).FindByClientIdAsync(ClientId);
            Assert.NotNull(dto);
            Assert.Equal(ClientId, dto!.Id);
        }

        [Fact]
        public async Task IsRedirectUriPresentInDatabase_delegates_to_the_store()
        {
            var db = NewDb(); await Seed(db);
            Assert.True(await NewService(db).IsRedirectUriPresentInDatabase(RedirectUri));
            Assert.False(await NewService(db).IsRedirectUriPresentInDatabase("https://nope.example"));
        }

        [Fact]
        public async Task WasRedirectUriRegisteredToClient_delegates_to_the_store()
        {
            var db = NewDb(); await Seed(db);
            Assert.True(await NewService(db).WasRedirectUriRegisteredToClient(RedirectUri, ClientId.ToString()));
            Assert.False(await NewService(db).WasRedirectUriRegisteredToClient("https://nope.example", ClientId.ToString()));
        }

        [Fact]
        public async Task IsCodeWithVerifierValid_delegates_to_the_store()
        {
            const string verifier = "verifier-value-1234567890-abcdefghijklmnop";
            var db = NewDb(); await Seed(db, "the-code", S256(verifier));

            Assert.Null(await NewService(db).IsCodeWithVerifierValid(verifier, "the-code", ClientId.ToString()));
            Assert.Equal(OAuthErrorResponse.InvalidGrant,
                await NewService(db).IsCodeWithVerifierValid("wrong-verifier-000000000000000000000", "the-code", ClientId.ToString()));
        }
    }
}
