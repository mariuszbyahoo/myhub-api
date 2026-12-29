using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.Views;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-159 against the real schema (Postgres) and, where it matters, the real HTTP pipeline:
    //   - same viewer twice within 24 h -> +1, after 24 h -> +2 (fake clock);
    //   - an inaccessible gated video -> no count, still 204;
    //   - anonymous on a public video counts, and the stored row holds neither the IP nor an unsalted hash;
    //   - concurrent duplicate reports count once; retention purge keeps the total.
    [Collection("app")]
    public class VideoViewTests
    {
        private const string Ua = "Mozilla/5.0 (KAN-159 test)";
        private readonly AppFixture _app;
        public VideoViewTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Same_viewer_twice_within_24h_counts_once_and_again_after_24h()
        {
            var id = await SeedVideoAsync(isPublic: true);
            var clock = new FakeClock(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
            const string userId = "B2D6C9A0-0000-4000-8000-000000000159";

            Assert.Equal(ViewRecordOutcome.Counted, await RecordAsync(clock, id, userId));
            clock.Now = clock.Now.AddHours(23);
            Assert.Equal(ViewRecordOutcome.AlreadyCounted, await RecordAsync(clock, id, userId));
            Assert.Equal(1, await ViewCountAsync(id));

            clock.Now = clock.Now.AddHours(1).AddSeconds(1); // 24 h + 1 s after the first counted view
            Assert.Equal(ViewRecordOutcome.Counted, await RecordAsync(clock, id, userId));
            Assert.Equal(2, await ViewCountAsync(id));

            var keys = await ViewerKeysAsync(id);
            Assert.All(keys, k => Assert.Equal("user:" + userId.ToLowerInvariant(), k));
        }

        [Fact]
        public async Task Different_viewers_each_count()
        {
            var id = await SeedVideoAsync(isPublic: true);
            var clock = new FakeClock(DateTimeOffset.UtcNow);

            await RecordAsync(clock, id, "user-a");
            await RecordAsync(clock, id, "user-b");
            await RecordAsync(clock, id, userId: null, ip: "198.51.100.7");

            Assert.Equal(3, await ViewCountAsync(id));
        }

        [Fact]
        public async Task Inaccessible_gated_video_is_not_counted_and_still_answers_204()
        {
            var id = await SeedVideoAsync(isPublic: false);

            var anon = await PostViewAsync(id, "203.0.113.159");
            Assert.Equal(StatusCodes.Status204NoContent, anon.Response.StatusCode);

            var req = new HttpRequestMessage(HttpMethod.Post, $"/Films/{id}/view");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await SeedPlainViewerAsync());
            var signedIn = await _app.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NoContent, signedIn.StatusCode);

            Assert.Equal(0, await ViewCountAsync(id));
            Assert.Empty(await ViewerKeysAsync(id));
        }

        [Fact]
        public async Task Anonymous_view_on_public_video_counts_once_and_stores_no_ip_or_unsalted_hash()
        {
            var id = await SeedVideoAsync(isPublic: true);
            const string ip = "198.51.100.159";

            Assert.Equal(StatusCodes.Status204NoContent, (await PostViewAsync(id, ip)).Response.StatusCode);
            Assert.Equal(StatusCodes.Status204NoContent, (await PostViewAsync(id, ip)).Response.StatusCode); // dedup, same 204
            Assert.Equal(1, await ViewCountAsync(id));

            var key = Assert.Single(await ViewerKeysAsync(id));
            Assert.StartsWith("anon:", key);
            Assert.Equal("anon:".Length + 64, key.Length);
            Assert.DoesNotContain(ip, key);
            Assert.DoesNotContain(Ua, key);

            // Not any unsalted hash of the request identity...
            foreach (var material in new[] { ip, ip + "\n" + Ua, ip + Ua })
                Assert.NotEqual("anon:" + Sha256Hex(material), key);
            // ...but exactly the salted key for today.
            var deriver = _app.Services.GetRequiredService<ViewerKeyDeriver>();
            Assert.Equal(deriver.ForAnonymous(ip, Ua, DateTimeOffset.UtcNow), key);

            // No column of the row carries the IP.
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.VideoViews.AsNoTracking().SingleAsync(v => v.VideoId == id);
            Assert.DoesNotContain(ip, $"{row.Id}|{row.VideoId}|{row.ViewerKey}|{row.ViewedAt:O}");
        }

        [Fact]
        public async Task Registered_viewer_with_access_is_counted_under_the_user_key()
        {
            var id = await SeedVideoAsync(isPublic: false, freeForRegistered: true);
            var (token, userId) = await SeedPlainViewerWithIdAsync();

            var req = new HttpRequestMessage(HttpMethod.Post, $"/Films/{id}/view");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.NoContent, (await _app.Client.SendAsync(req)).StatusCode);

            Assert.Equal(1, await ViewCountAsync(id));
            Assert.Equal("user:" + userId.ToLowerInvariant(), Assert.Single(await ViewerKeysAsync(id)));
        }

        [Fact]
        public async Task Stale_stac_cookie_is_401_and_not_counted_as_anonymous()
        {
            var id = await SeedVideoAsync(isPublic: true);
            var req = new HttpRequestMessage(HttpMethod.Post, $"/Films/{id}/view");
            req.Headers.Add("Cookie", "stac=not-a-valid-jwt");

            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client.SendAsync(req)).StatusCode);
            Assert.Equal(0, await ViewCountAsync(id));
        }

        [Fact]
        public async Task Unknown_or_untranscoded_video_answers_204_without_counting()
        {
            Assert.Equal(StatusCodes.Status204NoContent, (await PostViewAsync(Guid.NewGuid(), "203.0.113.160")).Response.StatusCode);

            var untranscoded = await SeedVideoAsync(isPublic: true, transcoded: false);
            Assert.Equal(StatusCodes.Status204NoContent, (await PostViewAsync(untranscoded, "203.0.113.160")).Response.StatusCode);
            Assert.Equal(0, await ViewCountAsync(untranscoded));
        }

        [Fact]
        public async Task Concurrent_duplicate_reports_count_once()
        {
            var id = await SeedVideoAsync(isPublic: true);
            var now = DateTime.UtcNow;

            var attempts = Enumerable.Range(0, 12).Select(async _ =>
            {
                using var scope = _app.NewScope();
                var repo = scope.ServiceProvider.GetRequiredService<IVideoViewRepository>();
                return await repo.TryRecordViewAsync(id, "user:concurrent", now, VideoViewService.DedupWindow);
            });
            var results = await Task.WhenAll(attempts);

            Assert.Equal(1, results.Count(r => r));
            Assert.Equal(1, await ViewCountAsync(id));
            Assert.Single(await ViewerKeysAsync(id));
        }

        [Fact]
        public async Task Retention_purge_deletes_rows_older_than_30_days_and_keeps_the_total()
        {
            var id = await SeedVideoAsync(isPublic: true);
            var clock = new FakeClock(DateTimeOffset.UtcNow.AddDays(-31));
            await RecordAsync(clock, id, "old-viewer");
            clock.Now = DateTimeOffset.UtcNow;
            await RecordAsync(clock, id, "recent-viewer");
            Assert.Equal(2, await ViewCountAsync(id));

            using (var scope = _app.NewScope())
                await NewService(scope, clock).PurgeExpiredViewsAsync();

            Assert.Equal(new[] { "user:recent-viewer" }, await ViewerKeysAsync(id));
            Assert.Equal(2, await ViewCountAsync(id));
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private sealed class FakeClock : TimeProvider
        {
            public DateTimeOffset Now;
            public FakeClock(DateTimeOffset now) => Now = now;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private VideoViewService NewService(IServiceScope scope, TimeProvider clock) => new(
            scope.ServiceProvider.GetRequiredService<IVideoViewRepository>(),
            scope.ServiceProvider.GetRequiredService<IContentAccessResolver>(),
            scope.ServiceProvider.GetRequiredService<ViewerKeyDeriver>(),
            clock);

        private async Task<ViewRecordOutcome> RecordAsync(TimeProvider clock, Guid id, string? userId, string ip = "192.0.2.1")
        {
            using var scope = _app.NewScope();
            return await NewService(scope, clock).RecordViewAsync(id, userId, ip, Ua);
        }

        private Task<HttpContext> PostViewAsync(Guid id, string ip) =>
            _app.Server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Scheme = "https";
                c.Request.Path = $"/Films/{id}/view";
                c.Request.Headers.UserAgent = Ua;
                c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            });

        private async Task<long> ViewCountAsync(Guid id)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VideosMetadata.AsNoTracking().Where(v => v.Id == id).Select(v => v.ViewCount).SingleAsync();
        }

        private async Task<string[]> ViewerKeysAsync(Guid id)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VideoViews.AsNoTracking().Where(v => v.VideoId == id).OrderBy(v => v.ViewedAt)
                .Select(v => v.ViewerKey).ToArrayAsync();
        }

        private async Task<Guid> SeedVideoAsync(bool isPublic, bool freeForRegistered = false, bool transcoded = true)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "views", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = transcoded ? $"videos/{jobId}/master.m3u8" : null,
                IsPublic = isPublic, IncludedInSubscription = true, FreeForRegistered = freeForRegistered,
                CreatedOn = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return id;
        }

        private async Task<string> SeedPlainViewerAsync() => (await SeedPlainViewerWithIdAsync()).Token;

        // A registered user with no subscription, entitlement or admin role.
        private async Task<(string Token, string UserId)> SeedPlainViewerWithIdAsync()
        {
            var email = $"views-{Guid.NewGuid():N}@test.local";
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var u = new MyHubUser { UserName = email, Email = email };
            Assert.True((await users.CreateAsync(u, "Viewer!2026")).Succeeded);
            return (_app.MintToken("subscriber", email, u.Id), u.Id);
        }

        private static string Sha256Hex(string s) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    }
}
