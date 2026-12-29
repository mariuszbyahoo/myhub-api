using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-163 GET /Films/{id}/related?take=8 against the real schema (Postgres) and the real HTTP pipeline.
    // Rule v1: same collection first (most viewed first), then the rest of the catalog (most viewed first); self and
    // promo-only items excluded; gated videos stay listed with their flags; take 1–24; 404 for an unknown id.
    //
    // The catalog is shared with every other test in the collection, so the "fill" part of the list can contain
    // other tests' videos. Each test therefore gives its own fill videos a view count far above anything else in the
    // database (a fresh, increasing base per test) and checks (a) the relative order of its own videos and (b)
    // invariants that hold for the whole response (no self, no promo, the views order of the fill).
    [Collection("app")]
    public class RelatedVideosTests
    {
        private readonly AppFixture _app;
        public RelatedVideosTests(AppFixture app) => _app = app;

        // Each call returns a base higher than every earlier one, so this test's fill videos outrank all leftovers.
        private static long _viewBase = 1_000_000_000_000L;
        private static long NextViewBase() => Interlocked.Add(ref _viewBase, 1_000_000L);

        [Fact]
        public async Task Same_collection_comes_first_most_viewed_first_then_the_most_viewed_overall()
        {
            var hot = NextViewBase();
            var collection = await SeedCollectionAsync();
            var source = await SeedVideoAsync(collection, views: 5);
            var siblingLow = await SeedVideoAsync(collection, views: 0);
            var siblingHigh = await SeedVideoAsync(collection, views: 40);
            var fillTop = await SeedVideoAsync(null, views: hot + 3);
            var fillMid = await SeedVideoAsync(null, views: hot + 2);
            var fillLow = await SeedVideoAsync(null, views: hot + 1);

            var res = await GetAsync(source, take: 5);

            // Siblings first even though every fill video has far more views; then the fill by views.
            Assert.Equal(new[] { siblingHigh, siblingLow, fillTop, fillMid, fillLow }, res.Ids);
            AssertViewsOrderAfterCollection(res, collection);
        }

        [Fact]
        public async Task Self_is_excluded_and_take_smaller_than_the_collection_returns_only_siblings()
        {
            var hot = NextViewBase();
            var collection = await SeedCollectionAsync();
            var source = await SeedVideoAsync(collection, views: hot + 100); // the most viewed of all: still excluded
            var a = await SeedVideoAsync(collection, views: 3);
            var b = await SeedVideoAsync(collection, views: 2);
            var c = await SeedVideoAsync(collection, views: 1);
            await SeedVideoAsync(null, views: hot + 50);

            var res = await GetAsync(source, take: 2);

            Assert.Equal(new[] { a, b }, res.Ids);
            Assert.DoesNotContain(source, (await GetAsync(source, take: 24)).Ids);
            Assert.Equal(new[] { a, b, c }, (await GetAsync(source, take: 3)).Ids);
        }

        [Fact]
        public async Task Video_without_a_collection_gets_the_most_viewed_overall()
        {
            var hot = NextViewBase();
            var source = await SeedVideoAsync(null, views: 1);
            var first = await SeedVideoAsync(null, views: hot + 2);
            var second = await SeedVideoAsync(null, views: hot + 1);
            // A video that is in a collection is still eligible for the fill.
            var inOtherCollection = await SeedVideoAsync(await SeedCollectionAsync(), views: hot);

            var res = await GetAsync(source, take: 3);

            Assert.Equal(new[] { first, second, inOtherCollection }, res.Ids);
            var all = await GetAsync(source, take: 24);
            Assert.Equal(all.Tiles.Select(t => t.ViewCount).OrderByDescending(v => v), all.Tiles.Select(t => t.ViewCount));
        }

        [Fact]
        public async Task Promo_only_items_are_excluded_and_gated_videos_stay_listed_with_their_flags()
        {
            var hot = NextViewBase();
            var collection = await SeedCollectionAsync();
            var source = await SeedVideoAsync(collection, views: 0);
            var promoSibling = await SeedVideoAsync(collection, views: 999, promo: true);
            var promoFill = await SeedVideoAsync(null, views: hot + 10, promo: true);
            var gated = await SeedVideoAsync(collection, views: 1, isPublic: false, inSubscription: false);
            var fill = await SeedVideoAsync(null, views: hot + 5);

            var res = await GetAsync(source, take: 24);

            Assert.DoesNotContain(promoSibling, res.Ids);
            Assert.DoesNotContain(promoFill, res.Ids);
            Assert.Equal(new[] { gated, fill }, res.Ids.Take(2));
            var g = res.Tiles[0];
            Assert.False(g.IsPublic);
            Assert.False(g.IncludedInSubscription);
        }

        [Fact]
        public async Task Default_take_is_8()
        {
            var source = await SeedVideoAsync(null, views: 0);
            for (var i = 0; i < 9; i++) await SeedVideoAsync(null, views: i);

            var res = await SendAsync($"/Films/{source}/related", token: null);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(8, ParseTiles(await res.Content.ReadAsStringAsync()).Count);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(24)]
        public async Task Take_bounds_are_inclusive(int take)
        {
            var source = await SeedVideoAsync(null, views: 0);
            for (var i = 0; i < 25; i++) await SeedVideoAsync(null, views: i);

            var res = await GetAsync(source, take);
            Assert.Equal(take, res.Tiles.Count);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("25")]
        [InlineData("-1")]
        [InlineData("abc")]
        public async Task Take_out_of_range_is_400(string take)
        {
            var source = await SeedVideoAsync(null, views: 0);
            var res = await SendAsync($"/Films/{source}/related?take={take}", token: null);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        [Fact]
        public async Task Unknown_id_is_404()
        {
            var res = await SendAsync($"/Films/{Guid.NewGuid()}/related", token: null);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        [Fact]
        public async Task Non_guid_id_is_404()
        {
            var res = await SendAsync("/Films/not-a-guid/related", token: null);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        [Fact]
        public async Task Per_user_fields_are_the_callers_own_and_authenticated_responses_are_never_shared_cacheable()
        {
            var collection = await SeedCollectionAsync();
            var source = await SeedVideoAsync(collection, views: 0);
            var sibling = await SeedVideoAsync(collection, views: 1);
            var user = Guid.NewGuid().ToString();
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;
                db.VideoLikes.Add(new VideoLike { UserId = user, VideoId = sibling, CreatedAt = now });
                db.WatchlistItems.Add(new WatchlistItem { UserId = user, VideoId = sibling, AddedAt = now });
                db.WatchProgress.Add(new WatchProgress { UserId = user, VideoId = sibling, PositionSeconds = 42, UpdatedAt = now });
                await db.SaveChangesAsync();
            }

            var mine = await GetAsync(source, take: 1, token: _app.MintToken("subscriber", "related@test.local", user));
            var other = await GetAsync(source, take: 1, token: _app.MintToken("subscriber", "related@test.local", Guid.NewGuid().ToString()));
            var anon = await GetAsync(source, take: 1);

            Assert.Equal((sibling, true, true, (int?)42), mine.Tiles.Select(t => (t.Id, t.LikedByMe, t.InWatchlist, t.ProgressSeconds)).Single());
            Assert.Equal((sibling, false, false, (int?)null), other.Tiles.Select(t => (t.Id, t.LikedByMe, t.InWatchlist, t.ProgressSeconds)).Single());
            Assert.Equal((sibling, false, false, (int?)null), anon.Tiles.Select(t => (t.Id, t.LikedByMe, t.InWatchlist, t.ProgressSeconds)).Single());

            foreach (var r in new[] { mine.Response, other.Response })
            {
                var cc = r.Headers.CacheControl;
                Assert.NotNull(cc);
                Assert.True(cc!.Private && cc.NoStore, $"expected private, no-store, got '{cc}'");
                Assert.Contains("Authorization", r.Headers.Vary);
            }
            Assert.DoesNotContain("no-store", anon.Response.Headers.CacheControl?.ToString() ?? "");
            Assert.Contains("Authorization", anon.Response.Headers.Vary);
        }

        // ── helpers ────────────────────────────────────────────────────────────────────────────────────────────

        private sealed record TileView(Guid Id, long ViewCount, bool IsPublic, bool IncludedInSubscription,
            bool LikedByMe, bool InWatchlist, int? ProgressSeconds);

        private sealed record Related(HttpResponseMessage Response, List<TileView> Tiles)
        {
            public List<Guid> Ids => Tiles.Select(t => t.Id).ToList();
        }

        private void AssertViewsOrderAfterCollection(Related res, Guid collectionId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ids = res.Ids;
            var inCollection = db.VideosMetadata.Where(v => ids.Contains(v.Id) && v.CollectionId == collectionId)
                .Select(v => v.Id).ToHashSet();
            var flags = res.Tiles.Select(t => inCollection.Contains(t.Id)).ToList();
            // All same-collection tiles form a prefix.
            Assert.Equal(flags.OrderByDescending(f => f), flags);
            var fill = res.Tiles.Where(t => !inCollection.Contains(t.Id)).Select(t => t.ViewCount).ToList();
            Assert.Equal(fill.OrderByDescending(v => v), fill);
        }

        private Task<HttpResponseMessage> SendAsync(string url, string? token)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _app.Client.SendAsync(req);
        }

        private async Task<Related> GetAsync(Guid id, int take, string? token = null)
        {
            var res = await SendAsync($"/Films/{id}/related?take={take}", token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return new Related(res, ParseTiles(await res.Content.ReadAsStringAsync()));
        }

        private static List<TileView> ParseTiles(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.EnumerateArray().Select(f => new TileView(
                f.GetProperty("id").GetGuid(),
                f.GetProperty("viewCount").GetInt64(),
                f.GetProperty("isPublic").GetBoolean(),
                f.GetProperty("includedInSubscription").GetBoolean(),
                f.GetProperty("likedByMe").GetBoolean(),
                f.GetProperty("inWatchlist").GetBoolean(),
                f.GetProperty("progressSeconds").ValueKind == JsonValueKind.Null ? null : f.GetProperty("progressSeconds").GetInt32()))
                .ToList();
        }

        private async Task<Guid> SeedCollectionAsync()
        {
            var id = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Collections.Add(new Collection { Id = id, Name = "kan163-" + id.ToString("N"), Description = "", CreatedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return id;
        }

        private async Task<Guid> SeedVideoAsync(Guid? collectionId, long views, bool promo = false,
            bool isPublic = true, bool inSubscription = true)
        {
            var id = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, JobId = jobId, Name = "kan163-" + id.ToString("N"), Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = isPublic, IncludedInSubscription = inSubscription, DurationSeconds = 1000,
                ViewCount = views, CollectionId = collectionId,
                CreatedOn = DateTimeOffset.UtcNow,
            });
            if (promo)
                db.AboutPromoVideos.Add(new AboutPromoVideo { Id = Guid.NewGuid(), VideosMetadataId = id, Position = 0 });
            await db.SaveChangesAsync();
            return id;
        }
    }
}
