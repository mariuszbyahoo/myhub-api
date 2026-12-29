using System;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // HTTP-boundary coverage for the DeoVR VR handoff (reconciled to R2/Worker/HMAC):
    //   /deovr-launch      is gated by the SAME IContentAccessResolver as 2D — entitled viewer 200,
    //                      non-entitled anonymous 403, promo VR film anonymous 200.
    //   /deovr-descriptor  is gated by the stateless HMAC launch token — 200 with a valid token,
    //                      401 with a bad one, 400 when the token is missing; its path is R2-signed.
    [Collection("app")]
    public class DeoVRTests
    {
        private readonly AppFixture _app;
        public DeoVRTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Launch_is_200_for_an_entitled_viewer()
        {
            var id = await SeedVrFilmAsync(isPublic: false, promo: false);
            var token = await SeedEntitledViewerAsync(id);

            var req = new HttpRequestMessage(HttpMethod.Get, $"/api/videos/{id}/deovr-launch");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.StartsWith("deovr://", doc.RootElement.GetProperty("deeplinkUrl").GetString());
            Assert.Contains("/deovr-descriptor?token=", doc.RootElement.GetProperty("deovrJsonUrl").GetString());
        }

        [Fact]
        public async Task Launch_is_404_for_a_missing_film()
        {
            var res = await _app.Client.GetAsync($"/api/videos/{Guid.NewGuid()}/deovr-launch");
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode); // not a 500 (repo returns null for a bad id)
        }

        [Fact]
        public async Task Launch_is_403_for_a_non_entitled_anonymous_caller()
        {
            var id = await SeedVrFilmAsync(isPublic: false, promo: false);
            var res = await _app.Client.GetAsync($"/api/videos/{id}/deovr-launch");
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        [Fact]
        public async Task Promo_vr_film_is_anonymous_playable()
        {
            var id = await SeedVrFilmAsync(isPublic: false, promo: true);
            var res = await _app.Client.GetAsync($"/api/videos/{id}/deovr-launch");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.StartsWith("deovr://", doc.RootElement.GetProperty("deeplinkUrl").GetString());
        }

        [Fact]
        public async Task Descriptor_is_hmac_gated_and_serves_an_r2_signed_path()
        {
            var id = await SeedVrFilmAsync(isPublic: true, promo: false); // public so the launch is anon-reachable
            var launchRes = await _app.Client.GetAsync($"/api/videos/{id}/deovr-launch");
            Assert.Equal(HttpStatusCode.OK, launchRes.StatusCode);
            using var launch = JsonDocument.Parse(await launchRes.Content.ReadAsStringAsync());
            var descriptorPathAndQuery = new Uri(launch.RootElement.GetProperty("deovrJsonUrl").GetString()!).PathAndQuery;

            // Valid HMAC token from the launch -> 200, and the descriptor path is the R2/Worker-signed master.
            var okRes = await _app.Client.GetAsync(descriptorPathAndQuery);
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            using var d = JsonDocument.Parse(await okRes.Content.ReadAsStringAsync());
            var path = d.RootElement.GetProperty("path").GetString();
            Assert.StartsWith("https://media.test.local/videos/", path);           // R2/Worker host
            Assert.Contains("master.m3u8", path);
            Assert.Contains("token=", path);                                        // HMAC-signed delivery
            Assert.True(d.RootElement.GetProperty("is3d").GetBoolean());
            Assert.Equal("dome", d.RootElement.GetProperty("screenType").GetString());
            Assert.Equal("sbs", d.RootElement.GetProperty("stereoMode").GetString());

            // Bad token -> 401; missing token -> 400.
            var bad = await _app.Client.GetAsync($"/api/videos/{id}/deovr-descriptor?token=deadbeef&expires=9999999999");
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            var missing = await _app.Client.GetAsync($"/api/videos/{id}/deovr-descriptor?expires=9999999999");
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }

        [Fact]
        public async Task Descriptor_resolves_the_master_from_the_explicit_JobId_not_the_stored_path()
        {
            // VR reconcile with #3: DeoVR must resolve the HLS master via the canonical VideoStorageKeys
            // mapping (videos/{JobId}/master.m3u8), NOT by trusting the job id embedded in BlobUrl. Seed a
            // public VR film whose BlobUrl embeds a DIFFERENT job id than the explicit JobId column.
            var metadataId = Guid.NewGuid();
            var explicitJobId = Guid.NewGuid();
            var stalePathJobId = Guid.NewGuid();
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = metadataId, JobId = explicitJobId, Name = "vr", Description = "", Length = "00:00:10",
                    ThumbnailName = "", BlobUrl = $"videos/{stalePathJobId}/master.m3u8", CreatedOn = DateTimeOffset.UtcNow,
                    IsPublic = true, IncludedInSubscription = true, VideoFormat = VideoFormat.VR,
                    HlsMasterPlaylistPath = $"videos/{stalePathJobId}/master.m3u8",
                    Is3d = true, StereoMode = "sbs", ScreenType = "dome",
                });
                await db.SaveChangesAsync();
            }

            var launchRes = await _app.Client.GetAsync($"/api/videos/{metadataId}/deovr-launch");
            Assert.Equal(HttpStatusCode.OK, launchRes.StatusCode);
            using var launch = JsonDocument.Parse(await launchRes.Content.ReadAsStringAsync());
            var descPathAndQuery = new Uri(launch.RootElement.GetProperty("deovrJsonUrl").GetString()!).PathAndQuery;
            var okRes = await _app.Client.GetAsync(descPathAndQuery);
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            using var d = JsonDocument.Parse(await okRes.Content.ReadAsStringAsync());
            var path = d.RootElement.GetProperty("path").GetString();

            Assert.Contains($"videos/{explicitJobId}/master.m3u8", path); // explicit JobId won
            Assert.DoesNotContain(stalePathJobId.ToString(), path);       // BlobUrl's embedded id was ignored
        }

        // ── seeding ──────────────────────────────────────────────────────────────
        private async Task<Guid> SeedVrFilmAsync(bool isPublic, bool promo)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = "vr", Description = "", Length = "00:00:10", ThumbnailName = "",
                BlobUrl = $"videos/{jobId}/master.m3u8", CreatedOn = DateTimeOffset.UtcNow,
                IsPublic = isPublic, IncludedInSubscription = true, VideoFormat = VideoFormat.VR,
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                Is3d = true, StereoMode = "sbs", ScreenType = "dome",
            });
            if (promo)
                db.AboutPromoVideos.Add(new AboutPromoVideo { Id = Guid.NewGuid(), VideosMetadataId = id, Position = 0 });
            await db.SaveChangesAsync();
            return id;
        }

        // A viewer with a per-video entitlement (the resolver grants access). Returns their stac.
        private async Task<string> SeedEntitledViewerAsync(Guid videoId)
        {
            var email = $"vr-buyer-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var u = new MyHubUser { UserName = email, Email = email };
            Assert.True((await users.CreateAsync(u, "Buyer!2026")).Succeeded);
            db.Entitlements.Add(new Entitlement
            {
                Id = Guid.NewGuid(), UserId = u.Id, TargetType = ContentTargetType.Video, TargetId = videoId,
                StripePriceId = "price_vr", PaymentReference = "pi_vr", GrantedAtUtc = DateTime.UtcNow,
                // KAN-27 cooling-off enforcement: a NULL AccessFromUtc is deliberately NOT accessible
                // (EntitlementRepository.HasVideoEntitlement). An immediate grant opens at purchase time.
                AccessFromUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return _app.MintToken("subscriber", email, u.Id);
        }
    }
}
