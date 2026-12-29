using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-160 against the real schema (Postgres) and the real HTTP pipeline:
    //   - like twice -> +1; unlike twice -> back to the original count;
    //   - anonymous PUT/DELETE -> 401; unknown video -> 404;
    //   - concurrent likes from different users -> exact count; concurrent duplicates from one user -> +1.
    [Collection("app")]
    public class VideoLikeTests
    {
        private readonly AppFixture _app;
        public VideoLikeTests(AppFixture app) => _app = app;

        private sealed record LikeBody(bool Liked, int LikeCount);

        [Fact]
        public async Task Like_twice_counts_once_and_unlike_twice_returns_to_the_original_count()
        {
            const int original = 7;
            var id = await SeedVideoAsync(likeCount: original);
            var token = _app.MintToken("subscriber", "likes@test.local", Guid.NewGuid().ToString().ToUpperInvariant());

            var first = await SendAsync(HttpMethod.Put, id, token);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(new LikeBody(true, original + 1), await first.Content.ReadFromJsonAsync<LikeBody>());

            var second = await SendAsync(HttpMethod.Put, id, token);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(new LikeBody(true, original + 1), await second.Content.ReadFromJsonAsync<LikeBody>());
            Assert.Equal(original + 1, await LikeCountAsync(id));
            Assert.Equal(1, await LikeRowsAsync(id));

            var unlike1 = await SendAsync(HttpMethod.Delete, id, token);
            Assert.Equal(HttpStatusCode.OK, unlike1.StatusCode);
            Assert.Equal(new LikeBody(false, original), await unlike1.Content.ReadFromJsonAsync<LikeBody>());

            var unlike2 = await SendAsync(HttpMethod.Delete, id, token);
            Assert.Equal(HttpStatusCode.OK, unlike2.StatusCode);
            Assert.Equal(new LikeBody(false, original), await unlike2.Content.ReadFromJsonAsync<LikeBody>());
            Assert.Equal(original, await LikeCountAsync(id));
            Assert.Equal(0, await LikeRowsAsync(id));
        }

        [Fact]
        public async Task User_id_case_does_not_create_a_second_like()
        {
            var id = await SeedVideoAsync();
            var userId = Guid.NewGuid().ToString();

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, id, _app.MintToken("subscriber", "a@test.local", userId.ToUpperInvariant()))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, id, _app.MintToken("subscriber", "a@test.local", userId.ToLowerInvariant()))).StatusCode);

            Assert.Equal(1, await LikeCountAsync(id));
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(userId.ToLowerInvariant(), await db.VideoLikes.Where(l => l.VideoId == id).Select(l => l.UserId).SingleAsync());
        }

        [Fact]
        public async Task Anonymous_like_and_unlike_are_401_and_change_nothing()
        {
            var id = await SeedVideoAsync(likeCount: 3);

            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Put, id, token: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Delete, id, token: null)).StatusCode);

            Assert.Equal(3, await LikeCountAsync(id));
            Assert.Equal(0, await LikeRowsAsync(id));
        }

        [Fact]
        public async Task Unknown_video_is_404()
        {
            var token = _app.MintToken("subscriber", "likes404@test.local", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, Guid.NewGuid(), token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, Guid.NewGuid(), token)).StatusCode);
        }

        [Fact]
        public async Task Gated_video_visible_in_the_catalog_can_be_liked_by_a_registered_user_without_access()
        {
            // The catalog lists every video regardless of access tier, so "visible" does not require playback access.
            var id = await SeedVideoAsync(isPublic: false);
            var token = _app.MintToken("subscriber", "gated@test.local", Guid.NewGuid().ToString());

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, id, token)).StatusCode);
            Assert.Equal(1, await LikeCountAsync(id));
        }

        [Fact]
        public async Task Concurrent_likes_from_different_users_give_the_exact_count()
        {
            var id = await SeedVideoAsync();
            const int users = 25;
            var now = DateTime.UtcNow;

            var attempts = Enumerable.Range(0, users).Select(async i =>
            {
                using var scope = _app.NewScope();
                var repo = scope.ServiceProvider.GetRequiredService<IVideoLikeRepository>();
                return await repo.SetLikeAsync(id, $"concurrent-user-{i}", like: true, now);
            });
            var results = await Task.WhenAll(attempts);

            Assert.All(results, r => Assert.True(r!.Liked));
            Assert.Equal(users, await LikeCountAsync(id));
            Assert.Equal(users, await LikeRowsAsync(id));
        }

        [Fact]
        public async Task Concurrent_duplicate_likes_from_one_user_count_once()
        {
            var id = await SeedVideoAsync();
            var now = DateTime.UtcNow;

            var attempts = Enumerable.Range(0, 12).Select(async _ =>
            {
                using var scope = _app.NewScope();
                var repo = scope.ServiceProvider.GetRequiredService<IVideoLikeRepository>();
                return await repo.SetLikeAsync(id, "same-user", like: true, now);
            });
            var results = await Task.WhenAll(attempts);

            Assert.All(results, r => Assert.True(r!.Liked));
            Assert.Equal(1, await LikeCountAsync(id));
            Assert.Equal(1, await LikeRowsAsync(id));
        }

        [Fact]
        public async Task Deleting_the_video_cascades_its_likes()
        {
            var id = await SeedVideoAsync();
            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<IVideoLikeRepository>().SetLikeAsync(id, "cascade-user", true, DateTime.UtcNow);

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.VideosMetadata.Where(v => v.Id == id).ExecuteDeleteAsync();
            }

            Assert.Equal(0, await LikeRowsAsync(id));
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private Task<HttpResponseMessage> SendAsync(HttpMethod method, Guid id, string? token)
        {
            var req = new HttpRequestMessage(method, $"/Films/{id}/like");
            if (token != null)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _app.Client.SendAsync(req);
        }

        private async Task<int> LikeCountAsync(Guid id)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VideosMetadata.AsNoTracking().Where(v => v.Id == id).Select(v => v.LikeCount).SingleAsync();
        }

        private async Task<int> LikeRowsAsync(Guid id)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VideoLikes.AsNoTracking().CountAsync(l => l.VideoId == id);
        }

        private async Task<Guid> SeedVideoAsync(bool isPublic = true, int likeCount = 0)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "likes", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = isPublic, IncludedInSubscription = true, LikeCount = likeCount,
                CreatedOn = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return id;
        }
    }
}
