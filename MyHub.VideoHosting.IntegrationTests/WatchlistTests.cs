using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-161 against the real schema (Postgres) and the real HTTP pipeline:
    //   - PUT/DELETE /me/watchlist/{id} idempotent (204), PUT unknown video 404, anonymous 401;
    //   - GET /me/watchlist paged, newest-added first, FilmsPaginatedResultDto shape;
    //   - user A never sees (or changes) user B's list; items of a deleted video disappear (cascade).
    [Collection("app")]
    public class WatchlistTests
    {
        private readonly AppFixture _app;
        public WatchlistTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Add_twice_stores_one_item_and_keeps_the_first_AddedAt()
        {
            var id = await SeedVideoAsync();
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", token)).StatusCode);
            var firstAddedAt = await AddedAtAsync(userId, id);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", token)).StatusCode);

            Assert.Equal(1, await ItemRowsAsync(userId));
            Assert.Equal(firstAddedAt, await AddedAtAsync(userId, id));
        }

        [Fact]
        public async Task Remove_twice_is_204_both_times_and_removing_an_absent_item_is_204()
        {
            var id = await SeedVideoAsync();
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", token);

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/me/watchlist/{id}", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/me/watchlist/{id}", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/me/watchlist/{Guid.NewGuid()}", token)).StatusCode);
            Assert.Equal(0, await ItemRowsAsync(userId));
        }

        [Fact]
        public async Task User_id_case_does_not_create_a_second_item()
        {
            var id = await SeedVideoAsync();
            var userId = Guid.NewGuid().ToString();

            await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", Token(userId.ToUpperInvariant()));
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", Token(userId.ToLowerInvariant()));

            Assert.Equal(1, await ItemRowsAsync(userId));
            var page = await GetPageAsync(Token(userId.ToUpperInvariant()));
            Assert.Equal(new[] { id }, page.Ids);
        }

        [Fact]
        public async Task Anonymous_calls_are_401()
        {
            var id = await SeedVideoAsync();
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Delete, $"/me/watchlist/{id}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/me/watchlist", null)).StatusCode);
        }

        [Fact]
        public async Task Adding_an_unknown_video_is_404_and_stores_nothing()
        {
            var userId = Guid.NewGuid().ToString();
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/me/watchlist/{Guid.NewGuid()}", Token(userId))).StatusCode);
            Assert.Equal(0, await ItemRowsAsync(userId));
        }

        [Fact]
        public async Task List_is_paged_and_ordered_newest_added_first()
        {
            var userId = Guid.NewGuid().ToString();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            // Added in this order, one minute apart: v0 oldest ... v4 newest.
            var videos = new List<Guid>();
            for (var i = 0; i < 5; i++)
            {
                var v = await SeedVideoAsync(name: $"wl-{i}");
                videos.Add(v);
                using var scope = _app.NewScope();
                Assert.True(await scope.ServiceProvider.GetRequiredService<IWatchlistRepository>().AddAsync(v, userId, t0.AddMinutes(i)));
            }
            var expected = Enumerable.Reverse(videos).ToList();
            var token = Token(userId);

            var p1 = await GetPageAsync(token, "?pageNumber=1&pageSize=2");
            var p2 = await GetPageAsync(token, "?pageNumber=2&pageSize=2");
            var p3 = await GetPageAsync(token, "?pageNumber=3&pageSize=2");

            Assert.Equal(expected.Take(2), p1.Ids);
            Assert.Equal(expected.Skip(2).Take(2), p2.Ids);
            Assert.Equal(expected.Skip(4), p3.Ids);
            Assert.Equal((1, 3, true), (p1.CurrentPage, p1.TotalPages, p1.HasMore));
            Assert.Equal((2, 3, true), (p2.CurrentPage, p2.TotalPages, p2.HasMore));
            Assert.Equal((3, 3, false), (p3.CurrentPage, p3.TotalPages, p3.HasMore));

            // Default paging returns everything (5 < 24) in the same order.
            Assert.Equal(expected, (await GetPageAsync(token)).Ids);
            // Out-of-range paging is normalised, not an error.
            var normalised = await GetPageAsync(token, "?pageNumber=0&pageSize=0");
            Assert.Equal(1, normalised.CurrentPage);
            Assert.Equal(expected, normalised.Ids);
        }

        [Fact]
        public async Task User_A_never_sees_or_changes_user_Bs_list()
        {
            var forA = await SeedVideoAsync();
            var forB = await SeedVideoAsync();
            var shared = await SeedVideoAsync();
            var a = Token(Guid.NewGuid().ToString());
            var b = Token(Guid.NewGuid().ToString());

            await SendAsync(HttpMethod.Put, $"/me/watchlist/{forA}", a);
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{shared}", a);
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{forB}", b);
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{shared}", b);

            // B removing the shared video (and A's video, which B never had) leaves A's list intact.
            await SendAsync(HttpMethod.Delete, $"/me/watchlist/{shared}", b);
            await SendAsync(HttpMethod.Delete, $"/me/watchlist/{forA}", b);

            Assert.Equal(new HashSet<Guid> { forA, shared }, (await GetPageAsync(a)).Ids.ToHashSet());
            Assert.Equal(new[] { forB }, (await GetPageAsync(b)).Ids);
        }

        [Fact]
        public async Task Deleting_the_video_removes_it_from_every_watchlist()
        {
            var id = await SeedVideoAsync();
            var userId = Guid.NewGuid().ToString();
            var token = Token(userId);
            await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", token);

            using (var scope = _app.NewScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().VideosMetadata.Where(v => v.Id == id).ExecuteDeleteAsync();

            Assert.Equal(0, await ItemRowsAsync(userId));
            Assert.Empty((await GetPageAsync(token)).Ids);
        }

        [Fact]
        public async Task Gated_video_is_listed_with_its_tile_flags_and_the_response_is_not_cacheable()
        {
            var id = await SeedVideoAsync(isPublic: false);
            var token = Token(Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, $"/me/watchlist/{id}", token)).StatusCode);

            var res = await SendAsync(HttpMethod.Get, "/me/watchlist", token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.True(res.Headers.CacheControl?.NoStore);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var tile = doc.RootElement.GetProperty("films").EnumerateArray().Single();
            Assert.Equal(id, tile.GetProperty("id").GetGuid());
            Assert.False(tile.GetProperty("isPublic").GetBoolean());
            Assert.False(tile.GetProperty("owned").GetBoolean());
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private sealed record Page(int CurrentPage, int TotalPages, bool HasMore, List<Guid> Ids);

        private string Token(string userId) => _app.MintToken("subscriber", "watchlist@test.local", userId);

        private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token)
        {
            var req = new HttpRequestMessage(method, url);
            if (token != null)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _app.Client.SendAsync(req);
        }

        private async Task<Page> GetPageAsync(string token, string query = "")
        {
            var res = await SendAsync(HttpMethod.Get, "/me/watchlist" + query, token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            return new Page(
                root.GetProperty("currentPage").GetInt32(),
                root.GetProperty("totalPages").GetInt32(),
                root.GetProperty("hasMore").GetBoolean(),
                root.GetProperty("films").EnumerateArray().Select(f => f.GetProperty("id").GetGuid()).ToList());
        }

        private async Task<int> ItemRowsAsync(string userId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var uid = userId.ToLowerInvariant();
            return await db.WatchlistItems.AsNoTracking().CountAsync(w => w.UserId == uid);
        }

        private async Task<DateTime> AddedAtAsync(string userId, Guid videoId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var uid = userId.ToLowerInvariant();
            return await db.WatchlistItems.AsNoTracking()
                .Where(w => w.UserId == uid && w.VideoId == videoId).Select(w => w.AddedAt).SingleAsync();
        }

        private async Task<Guid> SeedVideoAsync(bool isPublic = true, string name = "watchlist")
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
                CreatedOn = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return id;
        }
    }
}
