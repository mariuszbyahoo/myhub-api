using System.Collections.Generic;
using System.Text.Json;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The Section document is stored as jsonb and rendered from the SAME shared SectionJson.Options, so
    // the contract that matters is: a polymorphic Section[] round-trips (serialize -> deserialize) with
    // types, order, and nested values intact. These lock that in — including the human-readable on-disk
    // shape (string enums, "type" discriminator) that the EF converter and renderer both depend on.
    public class SectionEngineTests
    {
        private static T RoundTrip<T>(T value)
        {
            var json = JsonSerializer.Serialize(value, SectionJson.Options);
            return JsonSerializer.Deserialize<T>(json, SectionJson.Options)!;
        }

        [Fact]
        public void HeroSection_round_trips_through_shared_options()
        {
            var hero = new HeroSection
            {
                Heading = "Own your audience",
                Subheading = "creator-owned video",
                BackgroundImageKey = "https://media.test/bg.jpg",
                Cta = new Cta { Label = "Book a call", Mode = CtaMode.BookCall, Target = "https://calendly.test/x" }
            };

            var back = Assert.IsType<HeroSection>(RoundTrip<Section>(hero));
            Assert.Equal(hero.Heading, back.Heading);
            Assert.Equal(hero.Subheading, back.Subheading);
            Assert.Equal(hero.BackgroundImageKey, back.BackgroundImageKey);
            Assert.Equal(CtaMode.BookCall, back.Cta!.Mode);
            Assert.Equal("Book a call", back.Cta.Label);
            Assert.Equal("https://calendly.test/x", back.Cta.Target);
        }

        [Fact]
        public void RichTextSection_round_trips_through_shared_options()
        {
            var rich = new RichTextSection { Heading = "Why", Body = "Line one.\n\nLine two." };
            var back = Assert.IsType<RichTextSection>(RoundTrip<Section>(rich));
            Assert.Equal("Why", back.Heading);
            Assert.Equal("Line one.\n\nLine two.", back.Body);
        }

        [Fact]
        public void CtaBannerSection_round_trips_with_nested_cta()
        {
            var banner = new CtaBannerSection
            {
                Heading = "Ready?",
                Subheading = "short call",
                Cta = new Cta { Label = "Subscribe", Mode = CtaMode.Subscribe, SectionAnchor = "plans" }
            };
            var back = Assert.IsType<CtaBannerSection>(RoundTrip<Section>(banner));
            Assert.Equal("Ready?", back.Heading);
            Assert.Equal(CtaMode.Subscribe, back.Cta.Mode);
            Assert.Equal("plans", back.Cta.SectionAnchor);
        }

        [Fact]
        public void Polymorphic_list_preserves_type_and_order()
        {
            var doc = new List<Section>
            {
                new HeroSection { Heading = "H" },
                new RichTextSection { Body = "B" },
                new CtaBannerSection { Cta = new Cta { Label = "C", Mode = CtaMode.ExternalUrl, Target = "https://x" } }
            };

            var back = RoundTrip(doc);

            Assert.Collection(back,
                s => Assert.IsType<HeroSection>(s),
                s => Assert.IsType<RichTextSection>(s),
                s => Assert.IsType<CtaBannerSection>(s));
        }

        [Fact]
        public void Deserializes_when_type_discriminator_is_not_first()
        {
            // Postgres jsonb reorders object keys, so a stored Section won't have "type" first. The shared
            // options MUST tolerate that (AllowOutOfOrderMetadataProperties) or every DB read throws.
            const string reordered = "[{\"heading\":\"H\",\"cta\":{\"label\":\"Go\",\"mode\":\"BookCall\"},\"type\":\"hero\"}]";
            var back = JsonSerializer.Deserialize<List<Section>>(reordered, SectionJson.Options)!;
            var hero = Assert.IsType<HeroSection>(Assert.Single(back));
            Assert.Equal("H", hero.Heading);
            Assert.Equal(CtaMode.BookCall, hero.Cta!.Mode);
        }

        [Fact]
        public void On_disk_shape_uses_type_discriminator_and_string_enums()
        {
            var json = JsonSerializer.Serialize<Section>(
                new CtaBannerSection { Cta = new Cta { Label = "Book a call", Mode = CtaMode.BookCall } },
                SectionJson.Options);

            Assert.Contains("\"type\":\"ctaBanner\"", json); // polymorphic discriminator
            Assert.Contains("\"BookCall\"", json);            // enum-as-string, not a number
            Assert.DoesNotContain("\"mode\":2", json);
        }
    }
}
