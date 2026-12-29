using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-191 (EF Core / Npgsql / Identity / JwtBearer 7.x -> .NET 10 line) regression guards against the
    // REAL booted API + Postgres:
    //   * Npgsql timestamp behaviour: DateTime (UTC) and DateTimeOffset round-trip through timestamptz, and
    //     the values Npgsql refuses (Kind=Unspecified, non-zero offset) are still refused rather than
    //     silently shifted.
    //   * The whole sign-in chain as the SPA drives it: POST /account/login -> /auth/authorize -> code ->
    //     /auth/token -> playback with the stac cookie (JwtBearer, now JsonWebTokenHandler) -> refresh via
    //     the ltrt cookie -> playback again.
    [Collection("app")]
    public class NetTenUpgradeTests
    {
        private readonly AppFixture _app;
        public NetTenUpgradeTests(AppFixture app) => _app = app;

        private static readonly Guid ClientGuid = Guid.Parse(AppFixture.ClientId);
        // Same registered client/redirect as OAuthFlowTests (the "app" collection shares one database).
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";
        private const string Verifier = "net10-upgrade-pkce-verifier-material-0123456789-abcdefghijkl";
        private const string Password = "Upgrade!Check-2026";

        // Postgres stores microseconds; .NET ticks are 100 ns. Compare at the precision the column keeps.
        private static DateTime TruncateToMicroseconds(DateTime value) =>
            new(value.Ticks - value.Ticks % 10, value.Kind);

        // ============================ Npgsql timestamp behaviour ============================

        [Fact]
        public async Task Utc_DateTime_round_trips_through_timestamptz_and_comes_back_as_Utc()
        {
            var start = TruncateToMicroseconds(new DateTime(2026, 11, 3, 14, 15, 16, DateTimeKind.Utc).AddTicks(1234560));
            var end = TruncateToMicroseconds(DateTime.UtcNow.AddDays(30));
            var email = $"ts-{Guid.NewGuid():N}@test.local";

            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var user = new MyHubUser
                {
                    UserName = email, Email = email,
                    SubscriptionStartDateUTC = start, SubscriptionEndDateUTC = end,
                };
                Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            }

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var read = await db.Users.AsNoTracking().SingleAsync(u => u.Email == email);

                Assert.Equal(DateTimeKind.Utc, read.SubscriptionStartDateUTC.Kind);
                Assert.Equal(DateTimeKind.Utc, read.SubscriptionEndDateUTC.Kind);
                Assert.Equal(start, read.SubscriptionStartDateUTC);
                Assert.Equal(end, read.SubscriptionEndDateUTC);

                // Server-side comparison against a UTC parameter must agree with the in-memory value.
                Assert.True(await db.Users.AnyAsync(u => u.Email == email && u.SubscriptionEndDateUTC > DateTime.UtcNow));
            }
        }

        [Fact]
        public async Task Unspecified_kind_DateTime_is_still_rejected_by_timestamptz()
        {
            var email = $"ts-unspec-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new MyHubUser
            {
                Id = Guid.NewGuid().ToString(), UserName = email, NormalizedUserName = email.ToUpperInvariant(),
                Email = email, NormalizedEmail = email.ToUpperInvariant(), SecurityStamp = Guid.NewGuid().ToString(),
                SubscriptionStartDateUTC = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified),
                SubscriptionEndDateUTC = DateTime.UtcNow,
            });

            // Npgsql 6+ semantics, unchanged on the .NET 10 line: an ambiguous DateTime is never written to a
            // timestamptz column (it would otherwise be silently shifted by the server's time zone).
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            Assert.Contains("Kind=Unspecified", ex.ToString());
        }

        [Fact]
        public async Task Utc_DateTimeOffset_round_trips_and_non_utc_offset_is_rejected()
        {
            var createdOn = new DateTimeOffset(TruncateToMicroseconds(DateTime.UtcNow), TimeSpan.Zero);
            var id = Guid.NewGuid();

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(NewVideo(id, createdOn, freeForRegistered: false));
                await db.SaveChangesAsync();
            }

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var read = await db.VideosMetadata.AsNoTracking().SingleAsync(v => v.Id == id);
                Assert.Equal(TimeSpan.Zero, read.CreatedOn.Offset);
                Assert.Equal(createdOn, read.CreatedOn);
                Assert.Equal(createdOn.UtcTicks, read.CreatedOn.UtcTicks);
            }

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(NewVideo(Guid.NewGuid(), DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)), freeForRegistered: false));
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
                Assert.Contains("Offset", ex.ToString());
            }
        }

        // ============================ login -> token -> refresh -> playback ============================

        [Fact]
        public async Task Login_authorize_token_playback_refresh_playback_end_to_end()
        {
            await EnsureClientSeeded();
            var email = $"e2e-{Guid.NewGuid():N}@test.local";
            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
                Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            }
            var videoId = Guid.NewGuid();
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(NewVideo(videoId, DateTimeOffset.UtcNow, freeForRegistered: true));
                await db.SaveChangesAsync();
            }

            // Base address = ApiUrl, as in production: /auth/token stamps the REQUEST host as the token issuer
            // and JwtBearer validates it against ApiUrl. It is also https, because the Identity, stac and ltrt
            // cookies are all Secure and the cookie jar only replays them over https — like the browser.
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            var authorizeUrl = $"/auth/authorize?client_id={AppFixture.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                               $"&response_type=code&state=e2e&code_challenge={OAuthPkce.S256(Verifier)}&code_challenge_method=S256";

            // 1. JSON login, as the SPA does -> Identity cookie.
            var login = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, "/account/login")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email, password = Password, rememberMe = false }),
                    System.Text.Encoding.UTF8, "application/json"),
            }));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.Equal("signed_in", JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());

            // 2. /auth/authorize with the Identity cookie -> back to the SPA with a code.
            var authorize = await client.GetAsync(authorizeUrl);
            Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
            var landing = authorize.Headers.Location!;
            Assert.StartsWith(RedirectUri, landing.ToString());
            var code = HttpUtility.ParseQueryString(landing.Query)["code"];
            Assert.False(string.IsNullOrEmpty(code));

            // 3. Code exchange -> stac + ltrt cookies.
            var token = await client.PostAsync("/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code!,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = AppFixture.ClientId,
                ["code_verifier"] = Verifier,
            }));
            Assert.Equal(HttpStatusCode.OK, token.StatusCode);
            Assert.False(string.IsNullOrEmpty(JsonDocument.Parse(await token.Content.ReadAsStringAsync())
                .RootElement.GetProperty("access_token").GetString()));

            // 4. Playback authenticated by the stac COOKIE (JwtBearer OnMessageReceived).
            await AssertPlaybackOk(client, videoId);

            // 5. Refresh via the ltrt cookie -> rotated pair.
            var refresh = await client.PostAsync("/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = AppFixture.ClientId,
            }));
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
            Assert.True(refresh.Headers.TryGetValues("Set-Cookie", out var cookies));
            Assert.Contains(cookies!, c => c.StartsWith("stac="));
            Assert.Contains(cookies!, c => c.StartsWith("ltrt="));

            // 6. Playback again with the refreshed stac.
            await AssertPlaybackOk(client, videoId);
        }

        private static async Task AssertPlaybackOk(HttpClient client, Guid videoId)
        {
            var res = await client.GetAsync($"/Playback/{videoId}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("master.m3u8", await res.Content.ReadAsStringAsync());
        }

        private static VideoMetadata NewVideo(Guid id, DateTimeOffset createdOn, bool freeForRegistered)
        {
            var jobId = Guid.NewGuid();
            return new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "net10-upgrade", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = false, IncludedInSubscription = true, FreeForRegistered = freeForRegistered,
                CreatedOn = createdOn,
            };
        }

        private async Task EnsureClientSeeded()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.OAuthClients.AnyAsync(c => c.Id == ClientGuid))
            {
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = ClientGuid,
                    ClientSecret = "integration-secret",
                    RedirectUri = RedirectUri,
                    AllowedScopes = new List<AllowedScope>
                    {
                        new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientGuid }
                    }
                });
                await db.SaveChangesAsync();
            }
        }
    }

    internal static class OAuthPkce
    {
        public static string S256(string verifier)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(verifier));
            return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').Replace("=", "");
        }
    }
}
