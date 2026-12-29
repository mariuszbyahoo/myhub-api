using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-164 against the real schema (Postgres) and the real HTTP pipeline:
    //   - GET /Blobs/films?sort=newest|views|likes, default newest (unchanged order), stable tiebreak CreatedOn DESC, Id;
    //   - viewCount/likeCount on every tile; likedByMe/inWatchlist/progressSeconds for the authenticated viewer only;
    //   - a response built for user A is never returned to user B or to an anonymous caller, and authenticated
    //     responses are Cache-Control: private, no-store (+ Vary: Authorization);
    //   - a bounded number of SQL commands per page, independent of the page size (no N+1).
    // The catalog is shared with every other test in the collection, so each test seeds films under a unique name
    // and narrows the list with ?search=<that name>.
    [Collection("app")]
    public class CatalogSortAndViewerFieldsTests
    {
        private readonly AppFixture _app;
        public CatalogSortAndViewerFieldsTests(AppFixture app) => _app = app;

        // ── sort ────────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Default_order_is_newest_first_and_identical_to_sort_newest()
        {
            var tag = Tag();
            var t0 = DateTimeOffset.UtcNow.AddDays(-10);
            var oldest = await SeedAsync(tag, t0, views: 900, likes: 900);
            var middle = await SeedAsync(tag, t0.AddDays(1), views: 0, likes: 0);
            var newest = await SeedAsync(tag, t0.AddDays(2), views: 5, likes: 1);

            var omitted = await ListAsync(tag);
            var explicitNewest = await ListAsync(tag, sort: "newest");

            // Regression: omitting sort = today's CreatedOn DESC order, regardless of the counts.
            Assert.Equal(new[] { newest, middle, oldest }, omitted.Ids);
            Assert.Equal(omitted.Ids, explicitNewest.Ids);
            Assert.Equal(omitted.Body, explicitNewest.Body); // same bytes for the default and the explicit value
        }

        [Fact]
        public async Task Sort_views_orders_by_view_count_then_newest_then_id()
        {
            var tag = Tag();
            var t0 = DateTimeOffset.UtcNow.AddDays(-10);
            var top = await SeedAsync(tag, t0, views: 50, likes: 0);
            var tiedOlder = await SeedAsync(tag, t0.AddDays(1), views: 10, likes: 99);
            var tiedNewer = await SeedAsync(tag, t0.AddDays(2), views: 10, likes: 0);
            var none = await SeedAsync(tag, t0.AddDays(3), views: 0, likes: 50);

            var page = await ListAsync(tag, sort: "views");

            Assert.Equal(new[] { top, tiedNewer, tiedOlder, none }, page.Ids);
            Assert.Equal(new long[] { 50, 10, 10, 0 }, page.Tiles.Select(t => t.ViewCount));
        }

        [Fact]
        public async Task Sort_likes_orders_by_like_count_then_newest_then_id()
        {
            var tag = Tag();
            var t0 = DateTimeOffset.UtcNow.AddDays(-10);
            var top = await SeedAsync(tag, t0, views: 0, likes: 7);
            var tiedOlder = await SeedAsync(tag, t0.AddDays(1), views: 99, likes: 3);
            var tiedNewer = await SeedAsync(tag, t0.AddDays(2), views: 0, likes: 3);
            var none = await SeedAsync(tag, t0.AddDays(3), views: 50, likes: 0);

            var page = await ListAsync(tag, sort: "LIKES"); // case-insensitive

            Assert.Equal(new[] { top, tiedNewer, tiedOlder, none }, page.Ids);
            Assert.Equal(new[] { 7, 3, 3, 0 }, page.Tiles.Select(t => t.LikeCount));
        }

        [Fact]
        public async Task Exact_ties_are_broken_by_id_and_paging_neither_repeats_nor_skips()
        {
            var tag = Tag();
            var same = DateTimeOffset.UtcNow.AddDays(-3);
            var ids = new List<Guid>();
            for (var i = 0; i < 5; i++) ids.Add(await SeedAsync(tag, same, views: 1, likes: 1));
            var expected = ids.OrderBy(g => g, Comparer<Guid>.Create(CompareAsPostgresUuid)).ToList();

            foreach (var sort in new[] { "newest", "views", "likes" })
            {
                var paged = new List<Guid>();
                for (var p = 1; p <= 3; p++) paged.AddRange((await ListAsync(tag, sort: sort, pageNumber: p, pageSize: 2)).Ids);
                Assert.Equal(expected, paged);
            }
        }

        [Theory]
        [InlineData("popular")]
        [InlineData("1")]
        [InlineData("-1")]
        public async Task Unknown_sort_is_400(string sort)
        {
            var res = await SendAsync($"/Blobs/films?search={Tag()}&sort={Uri.EscapeDataString(sort)}", token: null);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // ── per-user fields + caching ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Per_user_fields_belong_to_the_caller_only_through_the_full_pipeline()
        {
            var tag = Tag();
            var t0 = DateTimeOffset.UtcNow.AddDays(-5);
            var liked = await SeedAsync(tag, t0, views: 3, likes: 1);
            var listed = await SeedAsync(tag, t0.AddDays(1), views: 0, likes: 0);
            var watched = await SeedAsync(tag, t0.AddDays(2), views: 0, likes: 0);
            var userA = Guid.NewGuid().ToString().ToUpperInvariant(); // stored lower-cased: the lookup must normalise
            var userB = Guid.NewGuid().ToString();
            await SeedEngagementAsync(userA, liked: liked, watchlisted: listed, progress: (watched, 120));
            await SeedEngagementAsync(userB, liked: null, watchlisted: watched, progress: null);

            // Interleave A, B, anonymous, A on the SAME URL: each answer must be built for its own caller.
            var a1 = await ListAsync(tag, token: Token(userA));
            var b = await ListAsync(tag, token: Token(userB));
            var anon = await ListAsync(tag);
            var a2 = await ListAsync(tag, token: Token(userA));

            foreach (var a in new[] { a1, a2 })
            {
                Assert.Equal((true, false, (int?)null), a.State(liked));
                Assert.Equal((false, true, (int?)null), a.State(listed));
                Assert.Equal((false, false, (int?)120), a.State(watched));
                AssertPrivate(a.Response);
            }

            Assert.Equal((false, false, (int?)null), b.State(liked));
            Assert.Equal((false, false, (int?)null), b.State(listed));
            Assert.Equal((false, true, (int?)null), b.State(watched));
            AssertPrivate(b.Response);

            Assert.All(anon.Tiles, t => Assert.Equal((false, false, (int?)null), (t.LikedByMe, t.InWatchlist, t.ProgressSeconds)));
            Assert.DoesNotContain("no-store", anon.Response.Headers.CacheControl?.ToString() ?? "");
            Assert.Contains("Authorization", anon.Response.Headers.Vary);

            // The public counts are the same for everyone.
            Assert.Equal(a1.Tiles.Select(t => (t.ViewCount, t.LikeCount)), anon.Tiles.Select(t => (t.ViewCount, t.LikeCount)));
            Assert.Equal((3L, 1), anon.Tiles.Where(t => t.Id == liked).Select(t => (t.ViewCount, t.LikeCount)).Single());
        }

        [Fact]
        public async Task Detail_carries_the_same_counts_and_per_user_fields()
        {
            var tag = Tag();
            var id = await SeedAsync(tag, DateTimeOffset.UtcNow, views: 12, likes: 4);
            var user = Guid.NewGuid().ToString();
            await SeedEngagementAsync(user, liked: id, watchlisted: id, progress: (id, 33));

            var mine = await SendAsync($"/Blobs/getMetadata?Id={id}", Token(user));
            var other = await SendAsync($"/Blobs/getMetadata?Id={id}", Token(Guid.NewGuid().ToString()));
            var anon = await SendAsync($"/Blobs/getMetadata?Id={id}", token: null);

            Assert.Equal((12L, 4, true, true, (int?)33), await DetailAsync(mine));
            Assert.Equal((12L, 4, false, false, (int?)null), await DetailAsync(other));
            Assert.Equal((12L, 4, false, false, (int?)null), await DetailAsync(anon));
            AssertPrivate(mine);
            AssertPrivate(other);
            Assert.DoesNotContain("no-store", anon.Headers.CacheControl?.ToString() ?? "");
        }

        [Fact]
        public async Task Watchlist_and_progress_tiles_carry_the_same_fields()
        {
            var tag = Tag();
            var id = await SeedAsync(tag, DateTimeOffset.UtcNow, views: 8, likes: 2);
            var user = Guid.NewGuid().ToString();
            await SeedEngagementAsync(user, liked: id, watchlisted: id, progress: (id, 77));

            foreach (var url in new[] { "/me/watchlist", "/me/progress" })
            {
                var res = await SendAsync(url, Token(user));
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                AssertPrivate(res);
                var tile = ParseTiles(await res.Content.ReadAsStringAsync()).Single(t => t.Id == id);
                Assert.Equal((8L, 2, true, true, (int?)77), (tile.ViewCount, tile.LikeCount, tile.LikedByMe, tile.InWatchlist, tile.ProgressSeconds));
            }
        }

        // ── query count ────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Sql_commands_per_page_are_bounded_and_do_not_grow_with_the_page_size()
        {
            var tag = Tag();
            var user = Guid.NewGuid().ToString();
            var t0 = DateTimeOffset.UtcNow.AddDays(-20);
            for (var i = 0; i < 12; i++)
            {
                var id = await SeedAsync(tag, t0.AddHours(i), views: i, likes: i);
                await SeedEngagementAsync(user, liked: id, watchlisted: id, progress: (id, i + 1));
            }

            var (small, smallPage) = await CountCatalogCommandsAsync(() => ListAsync(tag, token: Token(user), pageSize: 2));
            var (large, largePage) = await CountCatalogCommandsAsync(() => ListAsync(tag, token: Token(user), sort: "views", pageSize: 12));
            var (anon, _) = await CountCatalogCommandsAsync(() => ListAsync(tag, pageSize: 12));

            Assert.Equal(2, smallPage.Tiles.Count);
            Assert.Equal(12, largePage.Tiles.Count);
            Assert.All(largePage.Tiles, t => Assert.True(t.LikedByMe && t.InWatchlist && t.ProgressSeconds > 0));
            // count + page + prices + ownership (2: the page's collections, then covering entitlements) + per-user
            // engagement (1) = 6 for an authenticated page, whatever its size.
            Assert.Equal(small, large);
            Assert.InRange(large, 1, 6);
            // Anonymous: no ownership and no engagement query at all (count + page + prices).
            Assert.InRange(anon, 1, large - 3);
        }

        // ── helpers ────────────────────────────────────────────────────────────────────────────────────────────

        private sealed record TileView(Guid Id, long ViewCount, int LikeCount, bool LikedByMe, bool InWatchlist, int? ProgressSeconds);

        private sealed record PageView(HttpResponseMessage Response, string Body, List<TileView> Tiles)
        {
            public List<Guid> Ids => Tiles.Select(t => t.Id).ToList();
            public (bool, bool, int?) State(Guid id) => Tiles.Where(t => t.Id == id).Select(t => (t.LikedByMe, t.InWatchlist, t.ProgressSeconds)).Single();
        }

        private static string Tag() => "kan164-" + Guid.NewGuid().ToString("N");

        private string Token(string userId) => _app.MintToken("subscriber", "catalog@test.local", userId);

        private static void AssertPrivate(HttpResponseMessage res)
        {
            var cc = res.Headers.CacheControl;
            Assert.NotNull(cc);
            Assert.True(cc!.Private, $"expected private, got '{cc}'");
            Assert.True(cc.NoStore, $"expected no-store, got '{cc}'");
            Assert.False(cc.Public);
            Assert.Contains("Authorization", res.Headers.Vary);
        }

        private Task<HttpResponseMessage> SendAsync(string url, string? token)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _app.Client.SendAsync(req);
        }

        private async Task<PageView> ListAsync(string tag, string? sort = null, string? token = null, int pageNumber = 1, int pageSize = 24)
        {
            var url = $"/Blobs/films?search={tag}&pageNumber={pageNumber}&pageSize={pageSize}" + (sort == null ? "" : $"&sort={sort}");
            var res = await SendAsync(url, token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            return new PageView(res, body, ParseTiles(body));
        }

        private static List<TileView> ParseTiles(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("films").EnumerateArray().Select(f => new TileView(
                f.GetProperty("id").GetGuid(),
                f.GetProperty("viewCount").GetInt64(),
                f.GetProperty("likeCount").GetInt32(),
                f.GetProperty("likedByMe").GetBoolean(),
                f.GetProperty("inWatchlist").GetBoolean(),
                f.GetProperty("progressSeconds").ValueKind == JsonValueKind.Null ? null : f.GetProperty("progressSeconds").GetInt32()))
                .ToList();
        }

        private static async Task<(long, int, bool, bool, int?)> DetailAsync(HttpResponseMessage res)
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var r = doc.RootElement;
            return (r.GetProperty("viewCount").GetInt64(), r.GetProperty("likeCount").GetInt32(),
                r.GetProperty("likedByMe").GetBoolean(), r.GetProperty("inWatchlist").GetBoolean(),
                r.GetProperty("progressSeconds").ValueKind == JsonValueKind.Null ? null : r.GetProperty("progressSeconds").GetInt32());
        }

        private async Task<Guid> SeedAsync(string tag, DateTimeOffset createdOn, long views, int likes)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = tag, Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = true, IncludedInSubscription = true, DurationSeconds = 1000,
                ViewCount = views, LikeCount = likes,
                CreatedOn = createdOn,
            });
            await db.SaveChangesAsync();
            return id;
        }

        private async Task SeedEngagementAsync(string userId, Guid? liked, Guid? watchlisted, (Guid Id, int Seconds)? progress)
        {
            var uid = userId.ToLowerInvariant(); // the engagement tables store the id lower-cased
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            if (liked is { } l) db.VideoLikes.Add(new VideoLike { UserId = uid, VideoId = l, CreatedAt = now });
            if (watchlisted is { } w) db.WatchlistItems.Add(new WatchlistItem { UserId = uid, VideoId = w, AddedAt = now });
            if (progress is { } p) db.WatchProgress.Add(new WatchProgress { UserId = uid, VideoId = p.Id, PositionSeconds = p.Seconds, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        /// <summary>PostgreSQL orders uuid by its 16 bytes in big-endian (RFC 4122 string) order.</summary>
        private static int CompareAsPostgresUuid(Guid x, Guid y) =>
            string.CompareOrdinal(x.ToString("N"), y.ToString("N"));

        /// <summary>
        /// Counts the EF SQL commands the catalog request issues, via EF's DiagnosticListener. Only commands touching
        /// the catalog's tables are counted, so an unrelated background worker (e.g. the view-retention purge on
        /// "VideoViews") cannot inflate the number; the tests in this collection run sequentially.
        /// </summary>
        private static async Task<(int Count, T Result)> CountCatalogCommandsAsync<T>(Func<Task<T>> request)
        {
            var commands = new ConcurrentQueue<string>();
            using var observer = new EfCommandObserver(commands);
            using var subscription = DiagnosticListener.AllListeners.Subscribe(observer);
            var result = await request();
            var tables = new[] { "\"VideosMetadata\"", "\"ContentPrices\"", "\"Entitlements\"", "\"VideoLikes\"", "\"WatchlistItems\"", "\"WatchProgress\"" };
            var count = commands.Count(sql => tables.Any(sql.Contains));
            return (count, result);
        }

        private sealed class EfCommandObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
        {
            private readonly ConcurrentQueue<string> _sink;
            private readonly List<IDisposable> _subs = new();
            public EfCommandObserver(ConcurrentQueue<string> sink) => _sink = sink;

            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == DbLoggerCategory.Name)
                    lock (_subs) _subs.Add(listener.Subscribe(this));
            }

            public void OnNext(KeyValuePair<string, object?> e)
            {
                if (e.Key == RelationalEventId.CommandExecuting.Name && e.Value is CommandEventData data)
                    _sink.Enqueue(data.Command.CommandText);
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }

            public void Dispose()
            {
                lock (_subs) { foreach (var s in _subs) s.Dispose(); _subs.Clear(); }
            }
        }
    }
}
