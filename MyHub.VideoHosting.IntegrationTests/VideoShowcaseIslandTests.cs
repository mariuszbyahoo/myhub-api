using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // L3d VideoShowcase island — HTTP boundary. The SSR resolves FilmIds to promo-marked 2D films only
    // (VR / non-promo / unknown ids skipped), emits the data-island mount div carrying NO playback token
    // (caching invariant) + exactly one island <script>, and the promo-gated /Playback endpoint the island
    // calls returns a descriptor for an eligible id and 401 for an ineligible/VR id (anonymous; KAN-153).
    [Collection("app")]
    public class VideoShowcaseIslandTests
    {
        private readonly AppFixture _app;
        public VideoShowcaseIslandTests(AppFixture app) => _app = app;

        private async Task<Guid> SeedFilmAsync(string title, VideoFormat format, bool isPromo)
        {
            var id = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = title, Description = "", Length = "", ThumbnailName = id + ".jpg",
                BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow,
                IsPublic = false, IncludedInSubscription = true, VideoFormat = format,
                HlsMasterPlaylistPath = $"videos/{id}/master.m3u8", JobId = id, // withHls -> passes the HLS gate
            });
            if (isPromo)
                db.AboutPromoVideos.Add(new AboutPromoVideo { Id = Guid.NewGuid(), VideosMetadataId = id, Position = 0 });
            await db.SaveChangesAsync();
            return id;
        }

        private async Task SeedPageAsync(string slug, List<Section> sections)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var existing = await db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
            if (existing != null) { db.Pages.Remove(existing); await db.SaveChangesAsync(); }
            var now = DateTime.UtcNow;
            db.Pages.Add(new Page { Slug = slug, IsHome = false, Title = "VS", PublishedDoc = sections, DraftDoc = sections, UpdatedAt = now, PublishedAt = now });
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task Renders_only_promo_2D_films_no_token_and_exactly_one_script()
        {
            var promo = await SeedFilmAsync("PromoFilmTitle", VideoFormat.TwoD, isPromo: true);
            var vr = await SeedFilmAsync("VrFilmTitle", VideoFormat.VR, isPromo: false);
            var nonPromo = await SeedFilmAsync("NonPromoTitle", VideoFormat.TwoD, isPromo: false);

            await SeedPageAsync("l3d-island", new List<Section>
            {
                new VideoShowcaseSection { Heading = "WatchNow", FilmIds = { promo, vr, nonPromo, Guid.NewGuid() } },
            });

            var res = await _app.Client.GetAsync("/pages/l3d-island");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();

            Assert.Contains("data-island=\"video-showcase\"", html);
            Assert.Contains("WatchNow", html);
            Assert.Contains("PromoFilmTitle", html);   // promo 2D -> included
            Assert.DoesNotContain("VrFilmTitle", html); // VR -> skipped
            Assert.DoesNotContain("NonPromoTitle", html); // not promo-marked -> skipped

            // Caching invariant: NO playback token / signed manifest URL in the SSR HTML.
            Assert.DoesNotContain("token=", html);
            Assert.DoesNotContain("master.m3u8", html);

            // Exactly one island script.
            Assert.Equal(1, html.Split("/islands/video-showcase.js").Length - 1);
            Assert.Contains("<script src=\"/islands/video-showcase.js\" defer></script>", html);
        }

        [Fact]
        public async Task Two_showcase_sections_emit_exactly_one_script()
        {
            var promo = await SeedFilmAsync("P", VideoFormat.TwoD, isPromo: true);
            await SeedPageAsync("l3d-island-2x", new List<Section>
            {
                new VideoShowcaseSection { Heading = "A", FilmIds = { promo } },
                new VideoShowcaseSection { Heading = "B", FilmIds = { promo } },
            });

            var html = await (await _app.Client.GetAsync("/pages/l3d-island-2x")).Content.ReadAsStringAsync();
            Assert.Equal(1, html.Split("/islands/video-showcase.js").Length - 1); // deduped
        }

        [Fact]
        public async Task Playback_descriptor_for_promo_and_401_for_ineligible_and_vr()
        {
            var promo = await SeedFilmAsync("Promo", VideoFormat.TwoD, isPromo: true);
            var nonPromo = await SeedFilmAsync("Gated", VideoFormat.TwoD, isPromo: false);
            var vr = await SeedFilmAsync("Vr", VideoFormat.VR, isPromo: false);

            // Eligible (promo) -> descriptor with a url (fetched client-side at play time).
            var ok = await _app.Client.GetAsync($"/Playback/{promo}");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("url", await ok.Content.ReadAsStringAsync());

            // Ineligible (gated non-promo) and VR (gated) -> 401 for the anonymous island (KAN-153: gated content
            // without a valid token is "authenticate and retry", not "no access").
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client.GetAsync($"/Playback/{nonPromo}")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client.GetAsync($"/Playback/{vr}")).StatusCode);
        }

        [Fact]
        public async Task Promo_films_picker_is_admin_gated()
        {
            var anon = await _app.Client.GetAsync("/admin/pages/promo-films");
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

            var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "/admin/pages/promo-films");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            var admin = await _app.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        }
    }
}
