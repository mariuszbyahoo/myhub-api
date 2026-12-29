using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // The creator role through the REAL stack (booted API + Postgres 16): role seeding, the creator claim surviving
    // a real authorization_code exchange, /auth/isAuthenticated roles, ownership-gated management over HTTP, owner
    // playback through the real ContentAccessResolver, GET /Films/mine, and the admin grant/revoke endpoints.
    [Collection("app")]
    public class CreatorRoleTests
    {
        private readonly AppFixture _app;
        public CreatorRoleTests(AppFixture app) => _app = app;

        private static readonly Guid ClientGuid = Guid.Parse(AppFixture.ClientId);
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";
        private const string Verifier = "creator-role-pkce-verifier-material-0123456789-abcdefghijklmnop";

        [Fact]
        public async Task The_creator_role_is_seeded_at_startup()
        {
            using var scope = _app.NewScope();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            Assert.True(await roles.RoleExistsAsync(RoleNames.Creator));
        }

        [Fact]
        public async Task A_creators_code_exchange_mints_a_stac_carrying_tier_and_creator_and_isAuthenticated_reports_both()
        {
            var (userId, email) = await SeedUserAsync(creator: true);
            var code = await SeedAuthCodeAsync(userId);

            // Dedicated client throughout: the exchange sets stac/ltrt cookies and the probe signs the Identity cookie
            // in; the shared client's jar would carry them into unrelated tests that expect an anonymous caller.
            using var isolated = _app.CreateClient(allowAutoRedirect: false);
            var res = await isolated.PostAsync("/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = RedirectUri,
                ["client_id"] = AppFixture.ClientId, ["code_verifier"] = Verifier,
            }));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var tokenDoc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var stac = tokenDoc.RootElement.GetProperty("access_token").GetString()!;

            var principal = new JwtSecurityTokenHandler().ValidateToken(stac, new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidAudience = AppFixture.ClientId.ToUpperInvariant(),
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AppFixture.JwtSecretKey)),
            }, out _);
            // Before: CheckSubscriptionStatus overwrote the role with the tier and the creator claim was lost.
            Assert.Equal(new[] { RoleNames.NonSubscriber, RoleNames.Creator },
                principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray());

            // /auth/isAuthenticated validates the issuer against ApiUrl, while a stac minted by the in-process code
            // exchange is issued for the TestServer's own base URL — so probe with a stac minted for ApiUrl carrying
            // the SAME role claims the exchange just produced.
            var probeStac = _app.MintTokenWithRoles(userId, email, principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray());
            var probe = new HttpRequestMessage(HttpMethod.Get, $"/Auth/isAuthenticated?clientId={AppFixture.ClientId}");
            probe.Headers.Add("Cookie", $"stac={probeStac}");
            var auth = await isolated.SendAsync(probe);
            using var authDoc = JsonDocument.Parse(await auth.Content.ReadAsStringAsync());
            Assert.Equal(RoleNames.NonSubscriber, authDoc.RootElement.GetProperty("userRole").GetString()); // unchanged meaning
            Assert.Equal(new[] { RoleNames.NonSubscriber, RoleNames.Creator },
                authDoc.RootElement.GetProperty("roles").EnumerateArray().Select(e => e.GetString()).ToArray());
        }

        [Fact]
        public async Task A_creator_manages_their_own_film_over_http_and_is_refused_on_someone_elses()
        {
            var (creatorId, email) = await SeedUserAsync(creator: true);
            var (otherId, _) = await SeedUserAsync(creator: true);
            var mine = await SeedFilmAsync(creatorId);
            var theirs = await SeedFilmAsync(otherId);
            var unowned = await SeedFilmAsync(null);
            var stac = _app.MintTokenWithRoles(creatorId, email, RoleNames.NonSubscriber, RoleNames.Creator);

            Assert.Equal(HttpStatusCode.OK, (await Send(stac, HttpMethod.Patch, "/Blobs/editMetadata", EditBody(mine))).StatusCode);
            Assert.Equal("Edited by owner", await FilmNameAsync(mine));

            foreach (var foreign in new[] { theirs, unowned })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Patch, "/Blobs/editMetadata", EditBody(foreign))).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Delete, $"/Blobs/deleteVideo?Id={foreign}")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Put, $"/Films/{foreign}/access", new { state = "Free" })).StatusCode);
                Assert.Equal("seed", await FilmNameAsync(foreign)); // untouched
            }

            // Publish (Free) is allowed on their own film; a price never is.
            Assert.Equal(HttpStatusCode.NoContent, (await Send(stac, HttpMethod.Put, $"/Films/{mine}/access", new { state = "Free" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Put, $"/Films/{mine}/access",
                new { state = "Vod", oneTimePrice = new { amount = 1500, currency = "pln" } })).StatusCode);

            // Admin areas stay closed.
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Get, "/Users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(stac, HttpMethod.Get, "/Blobs/marketingFilms")).StatusCode);
        }

        [Fact]
        public async Task Films_mine_returns_exactly_the_callers_films()
        {
            var (creatorId, email) = await SeedUserAsync(creator: true);
            var (otherId, _) = await SeedUserAsync(creator: true);
            var a = await SeedFilmAsync(creatorId);
            var b = await SeedFilmAsync(creatorId);
            await SeedFilmAsync(otherId);
            var stac = _app.MintTokenWithRoles(creatorId, email, RoleNames.NonSubscriber, RoleNames.Creator);

            var res = await Send(stac, HttpMethod.Get, "/Films/mine");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("films").EnumerateArray().Select(f => f.GetProperty("id").GetGuid()).ToHashSet();
            Assert.Equal(new HashSet<Guid> { a, b }, ids);
        }

        [Fact]
        public async Task The_owner_plays_their_own_gated_film_without_a_subscription_others_do_not()
        {
            var (creatorId, email) = await SeedUserAsync(creator: true);
            var (viewerId, viewerEmail) = await SeedUserAsync(creator: false);
            var film = await SeedFilmAsync(creatorId); // gated, in subscription, not free-for-registered

            var owner = await Send(_app.MintTokenWithRoles(creatorId, email, RoleNames.NonSubscriber, RoleNames.Creator),
                HttpMethod.Get, $"/Playback/{film}");
            var stranger = await Send(_app.MintTokenWithRoles(viewerId, viewerEmail, RoleNames.NonSubscriber),
                HttpMethod.Get, $"/Playback/{film}");

            Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
            Assert.Contains("master.m3u8", await owner.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Forbidden, stranger.StatusCode);
        }

        [Fact]
        public async Task Admin_grants_and_revokes_creator_idempotently_and_a_creator_cannot()
        {
            var (userId, _) = await SeedUserAsync(creator: false);
            var admin = _app.MintAdminToken();

            Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Post, $"/Users/{userId}/roles/creator")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Post, $"/Users/{userId}/roles/creator")).StatusCode);
            Assert.True(await IsCreatorAsync(userId));

            var (creatorId, creatorEmail) = await SeedUserAsync(creator: true);
            var creator = _app.MintTokenWithRoles(creatorId, creatorEmail, RoleNames.NonSubscriber, RoleNames.Creator);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(creator, HttpMethod.Delete, $"/Users/{userId}/roles/creator")).StatusCode);
            Assert.True(await IsCreatorAsync(userId));

            Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"/Users/{userId}/roles/creator")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"/Users/{userId}/roles/creator")).StatusCode);
            Assert.False(await IsCreatorAsync(userId));

            Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Post, $"/Users/{Guid.NewGuid()}/roles/creator")).StatusCode);
        }

        [Fact]
        public async Task A_revoked_creator_loses_film_management_immediately_even_with_a_creator_stac()
        {
            var (creatorId, email) = await SeedUserAsync(creator: true);
            var mine = await SeedFilmAsync(creatorId);
            var stac = _app.MintTokenWithRoles(creatorId, email, RoleNames.NonSubscriber, RoleNames.Creator);
            Assert.Equal(HttpStatusCode.NoContent,
                (await Send(_app.MintAdminToken(), HttpMethod.Delete, $"/Users/{creatorId}/roles/creator")).StatusCode);

            var res = await Send(stac, HttpMethod.Patch, "/Blobs/editMetadata", EditBody(mine));

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal("seed", await FilmNameAsync(mine));
        }

        // ── helpers ──────────────────────────────────────────────────────────────────────────────

        private async Task<HttpResponseMessage> Send(string stac, HttpMethod method, string path, object? body = null)
        {
            var req = new HttpRequestMessage(method, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stac);
            if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return await _app.Client.SendAsync(req);
        }

        private static object EditBody(Guid id) => new
        {
            id, name = "Edited by owner", description = "d", length = "00:01:00", thumbnailName = "",
            blobUrl = "", createdOn = DateTimeOffset.UtcNow,
        };

        private async Task<(string id, string email)> SeedUserAsync(bool creator)
        {
            var email = $"creator-it-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var u = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(u, "Creator!2026")).Succeeded);
            Assert.True((await users.AddToRoleAsync(u, RoleNames.NonSubscriber)).Succeeded);
            if (creator) Assert.True((await users.AddToRoleAsync(u, RoleNames.Creator)).Succeeded);
            return (u.Id, email);
        }

        private async Task<Guid> SeedFilmAsync(string? ownerId)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "seed", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = false, IncludedInSubscription = true, FreeForRegistered = false,
                CreatedOn = DateTimeOffset.UtcNow, OwnerId = ownerId,
            });
            await db.SaveChangesAsync();
            return id;
        }

        private async Task<string> FilmNameAsync(Guid id)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (await db.VideosMetadata.AsNoTracking().SingleAsync(v => v.Id == id)).Name;
        }

        private async Task<bool> IsCreatorAsync(string userId)
        {
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            return await users.IsInRoleAsync((await users.FindByIdAsync(userId))!, RoleNames.Creator);
        }

        private async Task<string> SeedAuthCodeAsync(string userId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.OAuthClients.AnyAsync(c => c.Id == ClientGuid))
            {
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = ClientGuid, ClientSecret = "integration-secret", RedirectUri = RedirectUri,
                    AllowedScopes = new List<AllowedScope> { new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientGuid } },
                });
            }
            string challenge;
            using (var sha = SHA256.Create())
                challenge = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(Verifier)))
                    .Replace('+', '-').Replace('/', '_').Replace("=", "");
            var code = "creator-code-" + Guid.NewGuid().ToString("N");
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(), Code = code, ClientId = ClientGuid.ToString(), UserId = userId,
                RedirectUri = RedirectUri, CodeChallenge = challenge, CodeChallengeMethod = "S256",
                Expiration = DateTime.UtcNow.AddMinutes(1),
            });
            await db.SaveChangesAsync();
            return code;
        }
    }
}
