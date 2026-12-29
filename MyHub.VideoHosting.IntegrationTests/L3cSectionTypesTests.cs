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
    // HTTP-boundary render coverage for the L3c section types: a published page whose document contains the
    // new types renders 200 through the real host + real Postgres (jsonb round-trip incl. out-of-order
    // discriminators), and each type emits its distinctive fragment. Extended one type at a time.
    [Collection("app")]
    public class L3cSectionTypesTests
    {
        private readonly AppFixture _app;
        public L3cSectionTypesTests(AppFixture app) => _app = app;

        private async Task<string> SeedAndRenderAsync(string slug, List<Section> sections)
        {
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var existing = await db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
                if (existing != null) { db.Pages.Remove(existing); await db.SaveChangesAsync(); }
                var now = DateTime.UtcNow;
                db.Pages.Add(new Page
                {
                    Slug = slug, IsHome = false, Title = "L3c", PublishedDoc = sections, DraftDoc = sections,
                    UpdatedAt = now, PublishedAt = now,
                });
                await db.SaveChangesAsync();
            }
            var res = await _app.Client.GetAsync($"/pages/{slug}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }

        [Fact]
        public async Task FeatureGrid_renders()
        {
            var html = await SeedAndRenderAsync("l3c-featuregrid", new List<Section>
            {
                new FeatureGridSection
                {
                    Heading = "FeatureGridHeading",
                    Items = { new FeatureItem { Icon = "⚡", Title = "FeatureCardTitle", Body = "b" } },
                },
            });
            Assert.Contains("mk-feature-grid", html);
            Assert.Contains("FeatureGridHeading", html);
            Assert.Contains("FeatureCardTitle", html);
        }

        [Fact]
        public async Task Pricing_renders()
        {
            var html = await SeedAndRenderAsync("l3c-pricing", new List<Section>
            {
                new PricingSection
                {
                    Heading = "PricingHeading",
                    Tiers =
                    {
                        new PricingTier
                        {
                            Name = "PricingTierName", Price = "$29", Period = "mo",
                            Features = { "PricingFeatureItem" },
                            Cta = new Cta { Label = "Subscribe", Mode = CtaMode.Subscribe },
                        },
                    },
                },
            });
            Assert.Contains("mk-tiers", html);
            Assert.Contains("PricingTierName", html);
            Assert.Contains("PricingFeatureItem", html);
            Assert.Contains("$29", html);
        }

        [Fact]
        public async Task Testimonials_renders()
        {
            var html = await SeedAndRenderAsync("l3c-testimonials", new List<Section>
            {
                new TestimonialsSection
                {
                    Heading = "TestimonialsHeading",
                    Items = { new Testimonial { Quote = "TestimonialQuoteText", Author = "TestimonialAuthorName", Role = "Creator" } },
                },
            });
            Assert.Contains("mk-quote", html);
            Assert.Contains("TestimonialQuoteText", html);
            Assert.Contains("TestimonialAuthorName", html);
        }

        [Fact]
        public async Task Faq_renders()
        {
            var html = await SeedAndRenderAsync("l3c-faq", new List<Section>
            {
                new FaqSection
                {
                    Heading = "FaqHeading",
                    Items = { new FaqItem { Question = "FaqQuestionText", Answer = "FaqAnswerText" } },
                },
            });
            Assert.Contains("mk-faq-list", html);
            Assert.Contains("FaqQuestionText", html);
            Assert.Contains("FaqAnswerText", html);
        }

        [Fact]
        public async Task Footer_renders()
        {
            var html = await SeedAndRenderAsync("l3c-footer", new List<Section>
            {
                new FooterSection
                {
                    Copyright = "FooterCopyrightText",
                    Columns = { new FooterColumn { Title = "FooterColTitle", Links = { new FooterLink { Label = "FooterLinkLabel", Url = "/x" } } } },
                },
            });
            Assert.Contains("mk-footer-cols", html);
            Assert.Contains("FooterColTitle", html);
            Assert.Contains("FooterLinkLabel", html);
            Assert.Contains("FooterCopyrightText", html);
        }

        [Fact]
        public async Task LogoStrip_renders()
        {
            var html = await SeedAndRenderAsync("l3c-logostrip", new List<Section>
            {
                new LogoStripSection
                {
                    Heading = "LogoStripHeading",
                    Logos = { new LogoItem { ImageUrl = "https://media.test/logo-abc.png", Alt = "LogoAltText" } },
                },
            });
            Assert.Contains("mk-logos", html);
            Assert.Contains("logo-abc.png", html);
            Assert.Contains("LogoAltText", html);
        }

        [Fact]
        public async Task Gallery_renders()
        {
            var html = await SeedAndRenderAsync("l3c-gallery", new List<Section>
            {
                new GallerySection
                {
                    Heading = "GalleryHeading",
                    Images = { new GalleryImage { ImageUrl = "https://media.test/shot-xyz.jpg", Caption = "GalleryCaptionText" } },
                },
            });
            Assert.Contains("mk-gallery-grid", html);
            Assert.Contains("shot-xyz.jpg", html);
            Assert.Contains("GalleryCaptionText", html);
        }

        // A single page with EVERY L3c type together renders 200 (no dispatch/registration gap).
        [Fact]
        public async Task All_new_types_render_together()
        {
            var html = await SeedAndRenderAsync("l3c-all", new List<Section>
            {
                new FeatureGridSection { Items = { new FeatureItem { Title = "F" } } },
                new PricingSection { Tiers = { new PricingTier { Name = "P", Price = "$1" } } },
                new TestimonialsSection { Items = { new Testimonial { Quote = "Q", Author = "A" } } },
                new FaqSection { Items = { new FaqItem { Question = "Qn", Answer = "An" } } },
                new FooterSection { Copyright = "C" },
                new LogoStripSection { Logos = { new LogoItem { ImageUrl = "https://x/l.png" } } },
                new GallerySection { Images = { new GalleryImage { ImageUrl = "https://x/g.jpg" } } },
            });
            foreach (var cls in new[] { "mk-feature-grid", "mk-tiers", "mk-quote", "mk-faq-list", "mk-footer-cols", "mk-logos", "mk-gallery-grid" })
                Assert.Contains(cls, html);
        }

        // VideoShowcase render + island contract is covered in VideoShowcaseIslandTests.
    }
}
