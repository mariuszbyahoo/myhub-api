using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-162 against the real schema (Postgres) and the real HTTP pipeline:
    //   - PUT /me/progress/{id} upserts (last write wins), clamps to [0, DurationSeconds], floors fractions;
    //   - GET /me/progress?inProgress=true = 5 % < position < 95 % of a known duration, most recently updated first;
    //   - >= 95 % = finished: out of the in-progress list, row kept; videos without a duration excluded;
    //   - user isolation, anonymous 401, unknown video 404, missing body 400, per-user rate limit (429).
    [Collection("app")]
    public class WatchProgressTests
    {
        private readonly AppFixture _app;
        public WatchProgressTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Put_upserts_one_row_and_the_last_write_wins()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);

            Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(id, 300, token)).StatusCode);
            var first = await RowAsync(userId, id);
            Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(id, 120, token)).StatusCode);
            var second = await RowAsync(userId, id);

            Assert.Equal(1, await RowCountAsync(userId));
            Assert.Equal(300, first!.PositionSeconds);
            Assert.Equal(120, second!.PositionSeconds); // a rewind overwrites: no "max position" rule
            Assert.True(second.UpdatedAt >= first.UpdatedAt);
        }

        [Theory]
        [InlineData(-5, 0)]
        [InlineData(0, 0)]
        [InlineData(42.9, 42)]
        [InlineData(1000, 1000)]
        [InlineData(1000.5, 1000)]
        [InlineData(99999, 1000)]
        [InlineData(1e300, 1000)]
        public async Task Position_is_floored_and_clamped_to_the_duration(double sent, int stored)
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var userId = Guid.NewGuid().ToString();

            Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(id, sent, Token(userId))).StatusCode);
            Assert.Equal(stored, (await RowAsync(userId, id))!.PositionSeconds);
        }

        [Fact]
        public async Task Without_a_duration_the_position_is_kept_but_bounded()
        {
            var id = await SeedVideoAsync(durationSeconds: null);
            var userId = Guid.NewGuid().ToString();

            await PutAsync(id, 5000, Token(userId));
            Assert.Equal(5000, (await RowAsync(userId, id))!.PositionSeconds);
            await PutAsync(id, 1e12, Token(userId));
            Assert.Equal(IWatchProgressRepository.MaxPositionSeconds, (await RowAsync(userId, id))!.PositionSeconds);
        }

        [Fact]
        public async Task In_progress_window_is_strictly_between_5_and_95_percent_of_a_known_duration()
        {
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);
            // Duration 1000 s: 5 % = 50 s, 95 % = 950 s.
            var atFivePercent = await SeedVideoAsync(durationSeconds: 1000, name: "p-50");
            var justOverFive = await SeedVideoAsync(durationSeconds: 1000, name: "p-51");
            var middle = await SeedVideoAsync(durationSeconds: 1000, name: "p-500");
            var justUnder95 = await SeedVideoAsync(durationSeconds: 1000, name: "p-949");
            var at95 = await SeedVideoAsync(durationSeconds: 1000, name: "p-950");
            var noDuration = await SeedVideoAsync(durationSeconds: null, name: "p-null");
            var zeroDuration = await SeedVideoAsync(durationSeconds: 0, name: "p-zero");

            await PutAsync(atFivePercent, 50, token);
            await PutAsync(justOverFive, 51, token);
            await PutAsync(middle, 500, token);
            await PutAsync(justUnder95, 949, token);
            await PutAsync(at95, 950, token);
            await PutAsync(noDuration, 500, token);
            await PutAsync(zeroDuration, 10, token);

            var inProgress = await GetPageAsync(token, "?inProgress=true");
            Assert.Equal(new HashSet<Guid> { justOverFive, middle, justUnder95 }, inProgress.Tiles.Select(t => t.Id).ToHashSet());
            var tile = inProgress.Tiles.Single(t => t.Id == middle);
            Assert.Equal((500, 1000, false), (tile.PositionSeconds, tile.DurationSeconds, tile.Finished));

            // Without the filter every row is listed, finished ones flagged.
            var all = await GetPageAsync(token);
            Assert.Equal(7, all.Tiles.Count);
            Assert.True(all.Tiles.Single(t => t.Id == at95).Finished);
            Assert.False(all.Tiles.Single(t => t.Id == noDuration).Finished);
            Assert.Null(all.Tiles.Single(t => t.Id == noDuration).DurationSeconds);
        }

        [Fact]
        public async Task Reaching_95_percent_finishes_the_video_and_keeps_the_row()
        {
            var id = await SeedVideoAsync(durationSeconds: 600);
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);

            await PutAsync(id, 300, token);
            Assert.Equal(new[] { id }, (await GetPageAsync(token, "?inProgress=true")).Tiles.Select(t => t.Id));

            await PutAsync(id, 590, token); // >= 570 = 95 %
            Assert.Empty((await GetPageAsync(token, "?inProgress=true")).Tiles);
            Assert.Equal(590, (await RowAsync(userId, id))!.PositionSeconds);
            Assert.True((await GetPageAsync(token)).Tiles.Single().Finished);

            // Re-watching from the middle puts it back into progress (last write wins).
            await PutAsync(id, 100, token);
            Assert.Equal(new[] { id }, (await GetPageAsync(token, "?inProgress=true")).Tiles.Select(t => t.Id));
        }

        [Fact]
        public async Task List_is_most_recently_updated_first_and_paged()
        {
            var userId = Guid.NewGuid().ToString();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var videos = new List<Guid>();
            for (var i = 0; i < 5; i++)
            {
                var v = await SeedVideoAsync(durationSeconds: 1000, name: $"order-{i}");
                videos.Add(v);
                using var scope = _app.NewScope();
                Assert.Equal(500, await scope.ServiceProvider.GetRequiredService<IWatchProgressRepository>()
                    .UpsertAsync(v, userId, 500, t0.AddMinutes(i)));
            }
            // Touching the oldest moves it to the top.
            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<IWatchProgressRepository>().UpsertAsync(videos[0], userId, 600, t0.AddMinutes(10));

            var expected = new List<Guid> { videos[0], videos[4], videos[3], videos[2], videos[1] };
            var token = Token(userId);

            var p1 = await GetPageAsync(token, "?inProgress=true&pageNumber=1&pageSize=2");
            var p3 = await GetPageAsync(token, "?inProgress=true&pageNumber=3&pageSize=2");
            Assert.Equal(expected.Take(2), p1.Tiles.Select(t => t.Id));
            Assert.Equal(expected.Skip(4), p3.Tiles.Select(t => t.Id));
            Assert.Equal((1, 3, true), (p1.CurrentPage, p1.TotalPages, p1.HasMore));
            Assert.Equal((3, 3, false), (p3.CurrentPage, p3.TotalPages, p3.HasMore));
            Assert.Equal(expected, (await GetPageAsync(token, "?inProgress=true&pageNumber=0&pageSize=0")).Tiles.Select(t => t.Id));
            Assert.Equal(t0.AddMinutes(10), p1.Tiles[0].UpdatedAt);
        }

        [Fact]
        public async Task User_A_never_sees_or_changes_user_Bs_progress()
        {
            var shared = await SeedVideoAsync(durationSeconds: 1000);
            var onlyB = await SeedVideoAsync(durationSeconds: 1000);
            var a = Guid.NewGuid().ToString();
            var b = Guid.NewGuid().ToString();

            await PutAsync(shared, 200, Token(a));
            await PutAsync(shared, 700, Token(b));
            await PutAsync(onlyB, 300, Token(b));

            Assert.Equal(200, (await RowAsync(a, shared))!.PositionSeconds);
            Assert.Equal(700, (await RowAsync(b, shared))!.PositionSeconds);
            var listA = await GetPageAsync(Token(a), "?inProgress=true");
            Assert.Equal(new[] { shared }, listA.Tiles.Select(t => t.Id));
            Assert.Equal(200, listA.Tiles.Single().PositionSeconds);
            Assert.Equal(new HashSet<Guid> { shared, onlyB },
                (await GetPageAsync(Token(b), "?inProgress=true")).Tiles.Select(t => t.Id).ToHashSet());
        }

        [Fact]
        public async Task User_id_case_does_not_create_a_second_row()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var userId = Guid.NewGuid().ToString();

            await PutAsync(id, 100, Token(userId.ToUpperInvariant()));
            await PutAsync(id, 200, Token(userId.ToLowerInvariant()));

            Assert.Equal(1, await RowCountAsync(userId));
            Assert.Equal(200, (await RowAsync(userId, id))!.PositionSeconds);
        }

        [Fact]
        public async Task Anonymous_is_401_unknown_video_is_404_and_a_missing_position_is_400()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var userId = Guid.NewGuid().ToString();

            Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(id, 10, null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/me/progress?inProgress=true", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(Guid.NewGuid(), 10, Token(userId))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"/me/progress/{id}", Token(userId), "{}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await SendAsync(HttpMethod.Put, $"/me/progress/{id}", Token(userId), "{\"positionSeconds\":\"abc\"}")).StatusCode);
            Assert.Equal(0, await RowCountAsync(userId));
        }

        [Fact]
        public async Task Deleting_the_video_removes_its_progress()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var userId = Guid.NewGuid().ToString();
            await PutAsync(id, 500, Token(userId));

            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().VideosMetadata.Where(v => v.Id == id).ExecuteDeleteAsync();

            Assert.Equal(0, await RowCountAsync(userId));
            Assert.Empty((await GetPageAsync(Token(userId))).Tiles);
        }

        [Fact]
        public async Task Response_is_not_cacheable_and_tiles_carry_the_catalog_flags()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000, isPublic: false);
            var token = Token(Guid.NewGuid().ToString());
            await PutAsync(id, 500, token);

            var res = await SendAsync(HttpMethod.Get, "/me/progress?inProgress=true", token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.True(res.Headers.CacheControl?.NoStore);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var tile = doc.RootElement.GetProperty("films").EnumerateArray().Single();
            Assert.Equal(id, tile.GetProperty("id").GetGuid());
            Assert.False(tile.GetProperty("isPublic").GetBoolean());
            Assert.False(tile.GetProperty("owned").GetBoolean());
            Assert.Equal(500, tile.GetProperty("positionSeconds").GetInt32());
            Assert.Equal(1000, tile.GetProperty("durationSeconds").GetInt32());
        }

        [Fact]
        public async Task Put_is_rate_limited_per_user_and_another_user_is_unaffected()
        {
            var id = await SeedVideoAsync(durationSeconds: 1000);
            var noisy = Token(Guid.NewGuid().ToString());
            var bystander = Token(Guid.NewGuid().ToString());
            var limit = _app.Services.GetRequiredService<RateLimitSettings>()[RateLimitingExtensions.WatchProgress].PermitLimit;

            for (var i = 0; i < limit; i++)
                Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(id, i, noisy)).StatusCode);

            var rejected = await PutAsync(id, 1, noisy);
            Assert.Equal((HttpStatusCode)429, rejected.StatusCode);
            Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
            Assert.True(rejected.Headers.RetryAfter?.Delta?.TotalSeconds > 0);
            using (var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()))
                Assert.Equal(RateLimitingExtensions.ProblemTitle, body.RootElement.GetProperty("title").GetString());

            Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(id, 1, bystander)).StatusCode);
            // GET is not limited.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/me/progress", noisy)).StatusCode);
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private sealed record Tile(Guid Id, int PositionSeconds, int? DurationSeconds, bool Finished, DateTime UpdatedAt);
        private sealed record Page(int CurrentPage, int TotalPages, bool HasMore, List<Tile> Tiles);

        private string Token(string userId) => _app.MintToken("subscriber", "progress@test.local", userId);

        private Task<HttpResponseMessage> PutAsync(Guid videoId, double position, string? token) =>
            SendAsync(HttpMethod.Put, $"/me/progress/{videoId}", token,
                JsonSerializer.Serialize(new { positionSeconds = position }));

        private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token, string? json = null)
        {
            var req = new HttpRequestMessage(method, url);
            if (token != null)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (json != null)
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return _app.Client.SendAsync(req);
        }

        private async Task<Page> GetPageAsync(string token, string query = "")
        {
            var res = await SendAsync(HttpMethod.Get, "/me/progress" + query, token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            return new Page(
                root.GetProperty("currentPage").GetInt32(),
                root.GetProperty("totalPages").GetInt32(),
                root.GetProperty("hasMore").GetBoolean(),
                root.GetProperty("films").EnumerateArray().Select(f => new Tile(
                    f.GetProperty("id").GetGuid(),
                    f.GetProperty("positionSeconds").GetInt32(),
                    f.GetProperty("durationSeconds").ValueKind == JsonValueKind.Null ? null : f.GetProperty("durationSeconds").GetInt32(),
                    f.GetProperty("finished").GetBoolean(),
                    f.GetProperty("updatedAt").GetDateTime().ToUniversalTime())).ToList());
        }

        private async Task<int> RowCountAsync(string userId)
        {
            using var scope = _app.NewScope();
            var uid = userId.ToLowerInvariant();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WatchProgress.AsNoTracking()
                .CountAsync(p => p.UserId == uid);
        }

        private async Task<WatchProgress?> RowAsync(string userId, Guid videoId)
        {
            using var scope = _app.NewScope();
            var uid = userId.ToLowerInvariant();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WatchProgress.AsNoTracking()
                .SingleOrDefaultAsync(p => p.UserId == uid && p.VideoId == videoId);
        }

        private async Task<Guid> SeedVideoAsync(int? durationSeconds, bool isPublic = true, string name = "progress")
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = name, Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = isPublic, IncludedInSubscription = true,
                DurationSeconds = durationSeconds,
                CreatedOn = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return id;
        }
    }
}
