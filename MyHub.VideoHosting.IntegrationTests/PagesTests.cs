using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // HTTP-boundary coverage for the Section Engine's public server-rendered route through the real host:
    // the seeded showcase page renders (each of the three section types produces its fragment), the home
    // route resolves the IsHome page, and both "unknown slug" and "exists-but-unpublished" yield 404.
    [Collection("app")]
    public class PagesTests
    {
        private readonly AppFixture _app;
        public PagesTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Showcase_renders_200_with_every_section_type()
        {
            var res = await _app.Client.GetAsync("/pages/showcase");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("text/html", res.Content.Headers.ContentType?.MediaType);
            // Public marketing content carries a cacheable Cache-Control (for a future CF edge Cache Rule).
            Assert.Contains("public", res.Headers.CacheControl?.ToString() ?? "");
            Assert.Equal(TimeSpan.FromMinutes(5), res.Headers.CacheControl?.MaxAge);

            var html = await res.Content.ReadAsStringAsync();

            // Hero fragment: heading in an <h1> inside the hero band.
            Assert.Contains("mk-hero", html);
            Assert.Contains("Your videos. Your audience. Your revenue.", html);

            // RichText fragment: its heading rendered.
            Assert.Contains("mk-richtext", html);
            Assert.Contains("Built for creators who want to own the relationship", html);

            // CtaBanner fragment + the working external CTA (the public repository, new tab).
            Assert.Contains("mk-cta", html);
            Assert.Contains("Want one for your own audience?", html);
            Assert.Contains("class=\"mk-btn\"", html);
            Assert.Contains("Get the code", html);
            Assert.Contains("href=\"https://github.com/mariuszbyahoo/myhub-api\"", html);
            Assert.Contains("href=\"https://github.com/mariuszbyahoo/myhub-client\"", html);
            Assert.DoesNotContain("calendly.com", html);
            Assert.Contains("target=\"_blank\"", html);
        }

        [Fact]
        public async Task Showcase_head_has_seo_and_social_tags()
        {
            var html = await (await _app.Client.GetAsync("/pages/showcase")).Content.ReadAsStringAsync();
            // Canonical + og:url use the CLEAN client host (fixture ClientUrl=spa.test.local), not the api host.
            Assert.Contains("<link rel=\"canonical\" href=\"https://spa.test.local/showcase\"", html);
            Assert.Contains("property=\"og:url\" content=\"https://spa.test.local/showcase\"", html);
            Assert.Contains("property=\"og:title\"", html);
            Assert.Contains("property=\"og:type\" content=\"website\"", html);
            Assert.Contains("property=\"og:description\"", html);
            Assert.Contains("name=\"twitter:card\"", html);
            Assert.Contains("name=\"twitter:title\"", html);
            Assert.Contains("application/ld+json", html);
            Assert.Contains("schema.org", html);
            // The seeded showcase page has no OgImageKey -> no og:image/twitter:image, card = summary.
            Assert.DoesNotContain("property=\"og:image\"", html);
            Assert.Contains("name=\"twitter:card\" content=\"summary\"", html);
        }

        [Fact]
        public async Task Home_route_resolves_the_is_home_page()
        {
            var res = await _app.Client.GetAsync("/pages/");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var html = await res.Content.ReadAsStringAsync();
            // The seeded showcase page is IsHome, so "/pages/" renders the same hero.
            Assert.Contains("Your videos. Your audience. Your revenue.", html);
        }

        [Fact]
        public async Task Unknown_slug_returns_404()
        {
            var res = await _app.Client.GetAsync("/pages/no-such-page");
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        // L2: Subscribe/Register CTAs render as ABSOLUTE targets (the SSR page serves from the API host,
        // so a relative /subscribe would 404). Fixture: ApiUrl=test.myhub.local, ClientUrl=spa.test.local,
        // PaymentMode=Standalone (payments enabled -> Subscribe is NOT degraded).
        [Fact]
        public async Task Subscribe_and_register_ctas_render_absolute_targets()
        {
            const string slug = "cta-modes-it";
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (!await db.Pages.AnyAsync(p => p.Slug == slug))
                {
                    db.Pages.Add(new Page
                    {
                        Slug = slug,
                        IsHome = false,
                        Title = "CTA modes",
                        PublishedDoc = new List<Section>
                        {
                            new HeroSection { Heading = "H", Cta = new Cta { Label = "Subscribe", Mode = CtaMode.Subscribe } },
                            new CtaBannerSection { Heading = "B", Cta = new Cta { Label = "Register", Mode = CtaMode.Register } },
                        },
                        UpdatedAt = DateTime.UtcNow,
                        PublishedAt = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync();
                }
            }

            var res = await _app.Client.GetAsync($"/pages/{slug}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();

            Assert.Contains("href=\"https://spa.test.local/subscribe\"", html);                       // Subscribe -> CLIENT host
            Assert.Contains($"href=\"{AppFixture.SpaBase}/account/register\"", html);                  // Register -> SPA route
            Assert.DoesNotContain("/identity/", html, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Existing_but_unpublished_page_returns_404()
        {
            // A page whose PublishedDoc is null must never leak (draft-only) -> 404.
            const string slug = "draft-only-it";
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (!await db.Pages.AnyAsync(p => p.Slug == slug))
                {
                    db.Pages.Add(new Page
                    {
                        Slug = slug,
                        IsHome = false,
                        Title = "Draft only",
                        DraftDoc = new List<Section> { new HeroSection { Heading = "WIP" } },
                        PublishedDoc = null,
                        UpdatedAt = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync();
                }
            }

            var res = await _app.Client.GetAsync($"/pages/{slug}");
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }
}
