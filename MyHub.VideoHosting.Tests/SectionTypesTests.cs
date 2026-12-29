using System.Text.Json;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // L3c section types: each new type must round-trip (serialize -> deserialize -> equal) through the
    // SHARED SectionJson.Options as a polymorphic Section, so it stores and re-reads identically. One case
    // per type is added alongside the type itself.
    public class SectionTypesTests
    {
        private static T RoundTrip<T>(T value) =>
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, SectionJson.Options), SectionJson.Options)!;

        [Fact]
        public void FeatureGrid_round_trips()
        {
            var s = new FeatureGridSection
            {
                Heading = "Why MyHub",
                Items = { new FeatureItem { Icon = "⚡", Title = "Fast", Body = "adaptive streaming" } },
            };
            var back = Assert.IsType<FeatureGridSection>(RoundTrip<Section>(s));
            Assert.Equal("Why MyHub", back.Heading);
            var item = Assert.Single(back.Items);
            Assert.Equal("⚡", item.Icon);
            Assert.Equal("Fast", item.Title);
            Assert.Equal("adaptive streaming", item.Body);
        }

        [Fact]
        public void Pricing_round_trips()
        {
            var s = new PricingSection
            {
                Heading = "Plans",
                Tiers =
                {
                    new PricingTier
                    {
                        Name = "Pro", Price = "$29", Period = "mo",
                        Features = { "Everything", "Support" },
                        Cta = new Cta { Label = "Subscribe", Mode = CtaMode.Subscribe },
                    },
                },
            };
            var back = Assert.IsType<PricingSection>(RoundTrip<Section>(s));
            var tier = Assert.Single(back.Tiers);
            Assert.Equal("Pro", tier.Name);
            Assert.Equal("$29", tier.Price);
            Assert.Equal("mo", tier.Period);
            Assert.Equal(2, tier.Features.Count);
            Assert.Equal(CtaMode.Subscribe, tier.Cta!.Mode);
        }

        [Fact]
        public void Testimonials_round_trips()
        {
            var s = new TestimonialsSection
            {
                Heading = "Loved",
                Items = { new Testimonial { Quote = "Best", Author = "Ada", Role = "Creator" } },
            };
            var back = Assert.IsType<TestimonialsSection>(RoundTrip<Section>(s));
            var item = Assert.Single(back.Items);
            Assert.Equal("Best", item.Quote);
            Assert.Equal("Ada", item.Author);
            Assert.Equal("Creator", item.Role);
        }

        [Fact]
        public void Faq_round_trips()
        {
            var s = new FaqSection
            {
                Heading = "FAQ",
                Items = { new FaqItem { Question = "How?", Answer = "Like this." } },
            };
            var back = Assert.IsType<FaqSection>(RoundTrip<Section>(s));
            var item = Assert.Single(back.Items);
            Assert.Equal("How?", item.Question);
            Assert.Equal("Like this.", item.Answer);
        }

        [Fact]
        public void Footer_round_trips()
        {
            var s = new FooterSection
            {
                Copyright = "© 2026 MyHub",
                Columns =
                {
                    new FooterColumn { Title = "Product", Links = { new FooterLink { Label = "Pricing", Url = "/pricing" } } },
                },
            };
            var back = Assert.IsType<FooterSection>(RoundTrip<Section>(s));
            Assert.Equal("© 2026 MyHub", back.Copyright);
            var col = Assert.Single(back.Columns);
            Assert.Equal("Product", col.Title);
            var link = Assert.Single(col.Links);
            Assert.Equal("Pricing", link.Label);
            Assert.Equal("/pricing", link.Url);
        }

        [Fact]
        public void LogoStrip_round_trips()
        {
            var s = new LogoStripSection
            {
                Heading = "Trusted by",
                Logos = { new LogoItem { ImageUrl = "https://x/a.png", Alt = "Acme", Url = "https://acme" } },
            };
            var back = Assert.IsType<LogoStripSection>(RoundTrip<Section>(s));
            var logo = Assert.Single(back.Logos);
            Assert.Equal("https://x/a.png", logo.ImageUrl);
            Assert.Equal("Acme", logo.Alt);
            Assert.Equal("https://acme", logo.Url);
        }

        [Fact]
        public void Gallery_round_trips()
        {
            var s = new GallerySection
            {
                Heading = "Shots",
                Images = { new GalleryImage { ImageUrl = "https://x/1.jpg", Caption = "First" } },
            };
            var back = Assert.IsType<GallerySection>(RoundTrip<Section>(s));
            var img = Assert.Single(back.Images);
            Assert.Equal("https://x/1.jpg", img.ImageUrl);
            Assert.Equal("First", img.Caption);
        }

        [Fact]
        public void VideoShowcase_round_trips_with_ordered_film_ids()
        {
            var a = System.Guid.NewGuid();
            var b = System.Guid.NewGuid();
            var s = new VideoShowcaseSection { Heading = "Watch", FilmIds = { a, b } };
            var back = Assert.IsType<VideoShowcaseSection>(RoundTrip<Section>(s));
            Assert.Equal("Watch", back.Heading);
            Assert.Equal(new[] { a, b }, back.FilmIds); // order preserved
        }
    }
}
