using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-110 at the HTTP boundary: GET /Playback/{id} for a gated video flagged FreeForRegistered.
    //   anonymous                                  -> 401 (identity guard still runs first; KAN-153: authenticating is the fix)
    //   anonymous with a stale/invalid stac cookie -> 401 (the refresh signal is preserved)
    //   authenticated non-admin non-subscriber     -> 200 with a playback URL
    // plus the control: the same viewer on a gated video WITHOUT the flag is still 403.
    [Collection("app")]
    public class PlaybackFreeForRegisteredTests
    {
        private readonly AppFixture _app;
        public PlaybackFreeForRegisteredTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Anonymous_caller_is_401()
        {
            var id = await SeedGatedVideoAsync(freeForRegistered: true);
            var res = await _app.Client.GetAsync($"/Playback/{id}");
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        [Fact]
        public async Task Stale_stac_cookie_is_401_so_the_spa_refreshes()
        {
            var id = await SeedGatedVideoAsync(freeForRegistered: true);
            var req = new HttpRequestMessage(HttpMethod.Get, $"/Playback/{id}");
            req.Headers.Add("Cookie", "stac=not-a-valid-jwt");
            var res = await _app.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        [Fact]
        public async Task Registered_non_subscriber_gets_the_playback_url()
        {
            var id = await SeedGatedVideoAsync(freeForRegistered: true);
            var token = await SeedPlainViewerAsync();

            var req = new HttpRequestMessage(HttpMethod.Get, $"/Playback/{id}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("master.m3u8", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task Same_viewer_on_a_gated_video_without_the_flag_is_403()
        {
            var id = await SeedGatedVideoAsync(freeForRegistered: false);
            var token = await SeedPlainViewerAsync();

            var req = new HttpRequestMessage(HttpMethod.Get, $"/Playback/{id}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // ── seeding ──────────────────────────────────────────────────────────────
        private async Task<Guid> SeedGatedVideoAsync(bool freeForRegistered)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "ffr", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = false, IncludedInSubscription = true, FreeForRegistered = freeForRegistered,
                CreatedOn = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return id;
        }

        // A registered user with no subscription window, no entitlement and no admin role. Returns their stac.
        private async Task<string> SeedPlainViewerAsync()
        {
            var email = $"ffr-viewer-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var u = new MyHubUser { UserName = email, Email = email };
            Assert.True((await users.CreateAsync(u, "Viewer!2026")).Succeeded);
            // The role claim is irrelevant: the resolver reads admin/subscription state from the DB.
            return _app.MintToken("subscriber", email, u.Id);
        }
    }
}
