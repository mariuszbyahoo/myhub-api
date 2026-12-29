using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // HTTP-boundary coverage for the /about promo feature: the anonymous playback grant and the two
    // price<->promo 409 invariants. These cross the real endpoints + model binding + the single access
    // resolver against the real Postgres schema (partial unique index, cascade FK), complementing the
    // service-level AboutPromoServiceTests.
    [Collection("app")]
    public class PromoInvariantsTests
    {
        private readonly AppFixture _app;
        public PromoInvariantsTests(AppFixture app) => _app = app;

        // ── Access matrix: a promo film plays for ANONYMOUS callers (the /about carousel plays for visitors),
        // while an otherwise-identical NON-promo gated film 401s the same anonymous caller (KAN-153). ─────
        [Fact]
        public async Task Anonymous_can_play_a_promo_gated_film_but_not_a_plain_gated_film()
        {
            var promoId = await SeedVideoAsync(withActivePrice: false, withHls: true);
            var plainId = await SeedVideoAsync(withActivePrice: false, withHls: true);
            await MarkPromoDirectAsync(promoId);

            // Anonymous (no Authorization header) hits the real /Playback endpoint.
            var promoRes = await _app.Client.GetAsync($"/Playback/{promoId}");
            Assert.Equal(HttpStatusCode.OK, promoRes.StatusCode);

            var plainRes = await _app.Client.GetAsync($"/Playback/{plainId}");
            Assert.Equal(HttpStatusCode.Unauthorized, plainRes.StatusCode);
        }

        // ── Invariant 1: marking a film that has an active one-time price as a promo is a 409. ─────────────
        [Fact]
        public async Task Mark_promo_on_a_priced_film_conflicts()
        {
            var id = await SeedVideoAsync(withActivePrice: true, withHls: false);

            var res = await PutAsync($"/Films/{id}/promo", "{\"isPromo\":true}");

            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            // And it did NOT become a promo.
            Assert.False(await IsPromoInDbAsync(id));
        }

        // ── Invariant 2 (the other side of the same predicate): giving a promo film a one-time price
        // (moving it into a Vod state) is a 409 — the promo is not silently unmarked. ─────────────────────
        [Fact]
        public async Task Price_a_promo_film_conflicts()
        {
            var id = await SeedVideoAsync(withActivePrice: false, withHls: false);
            // Mark as promo through the real endpoint (no price -> 204).
            var mark = await PutAsync($"/Films/{id}/promo", "{\"isPromo\":true}");
            Assert.Equal(HttpStatusCode.NoContent, mark.StatusCode);

            // Now try to move it into a priced (Vod) state.
            var res = await PutAsync($"/Films/{id}/access",
                "{\"state\":\"Vod\",\"oneTimePrice\":{\"amount\":1500,\"currency\":\"pln\"}}");

            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            // Still a promo, still no active price.
            Assert.True(await IsPromoInDbAsync(id));
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.ContentPrices.AnyAsync(p => p.TargetId == id && p.Active));
        }

        // ── VR defense-in-depth: a VR film that somehow ended up a promo (legacy bad row) must NOT 500 the
        // public endpoint — GetPromos resolves the R2/TwoD provider uniformly, never the throwing VR stub. ──
        [Fact]
        public async Task GetPromos_does_not_500_when_a_VR_film_is_a_promo()
        {
            var vrId = await SeedVideoAsync(withActivePrice: false, withHls: true, format: VideoFormat.VR);
            await MarkPromoDirectAsync(vrId); // bypass the mark guard to reproduce the legacy bad state

            var res = await _app.Client.GetAsync("/About/promos");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode); // was a 500 when playback resolved by format
            var body = await res.Content.ReadAsStringAsync();
            Assert.Contains(vrId.ToString(), body); // the VR promo still yields a (R2) manifest URL
        }

        // ── The invariant: marking a VR film promo is a 409 (it can't inline-play in the carousel). ─────────
        [Fact]
        public async Task Mark_promo_on_a_VR_film_conflicts()
        {
            var id = await SeedVideoAsync(withActivePrice: false, withHls: true, format: VideoFormat.VR);

            var res = await PutAsync($"/Films/{id}/promo", "{\"isPromo\":true}");

            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.False(await IsPromoInDbAsync(id)); // never marked
        }

        private Task<HttpResponseMessage> PutAsync(string url, string json)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(req);
        }

        private async Task<Guid> SeedVideoAsync(bool withActivePrice, bool withHls, VideoFormat format = VideoFormat.TwoD)
        {
            var id = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = "promo-test", Description = "", Length = "", ThumbnailName = "",
                BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow,
                // Gated (not public): access to a promo film must come from the promo grant, not IsPublic.
                IsPublic = false, IncludedInSubscription = true, VideoFormat = format,
                HlsMasterPlaylistPath = withHls ? $"videos/{id}/master.m3u8" : null,
                JobId = withHls ? id : (Guid?)null,
            });
            if (withActivePrice)
            {
                db.ContentPrices.Add(new ContentPrice
                {
                    Id = Guid.NewGuid(), StripePriceId = "price_seed", TargetType = ContentTargetType.Video,
                    TargetId = id, Active = true, UnitAmount = 1500, Currency = "pln",
                });
            }
            await db.SaveChangesAsync();
            return id;
        }

        // Seed the promo membership directly (the "is promo" source of truth) for the playback test.
        private async Task MarkPromoDirectAsync(Guid videoId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AboutPromoVideos.Add(new AboutPromoVideo { Id = Guid.NewGuid(), VideosMetadataId = videoId, Position = 0 });
            await db.SaveChangesAsync();
        }

        private async Task<bool> IsPromoInDbAsync(Guid videoId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AboutPromoVideos.AnyAsync(p => p.VideosMetadataId == videoId);
        }
    }
}
