using System;
using System.Collections.Generic;
using System.Linq;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The /showcase content builder is pure/deterministic — the startup seed applies it once via
    // SaveDraft+Publish. These lock the ordered shape, that every "Book a call" CTA REUSES the given
    // (live) target rather than inventing one, and that the film ids + hero background are carried through.
    public class ShowcaseContentSeedTests
    {
        private static readonly Cta LiveBookCall =
            new Cta { Label = "Book a call", Mode = CtaMode.BookCall, Target = "https://calendly.com/studio/30min" };
        private static readonly List<Guid> FilmIds = new() { Guid.Parse("146f9987-b655-4449-8df6-7bf39ed76f0a") };
        private const string HeroBg = "https://myhub.com.pl/hero-myhub-bg.png";

        private static List<Section> Build() => ShowcaseContentSeed.BuildSections(LiveBookCall, FilmIds, HeroBg);

        [Fact]
        public void Builds_the_expected_ordered_section_types()
        {
            var doc = Build();
            Assert.Collection(doc,
                s => Assert.IsType<HeroSection>(s),
                s => Assert.IsType<FeatureGridSection>(s),
                s => Assert.IsType<VideoShowcaseSection>(s),
                s => Assert.IsType<RichTextSection>(s),
                s => Assert.IsType<PricingSection>(s),
                s => Assert.IsType<RichTextSection>(s), // footnote
                s => Assert.IsType<FaqSection>(s),
                s => Assert.IsType<CtaBannerSection>(s));
        }

        [Fact]
        public void Hero_carries_heading_background_and_reused_cta()
        {
            var hero = Build().OfType<HeroSection>().Single();
            Assert.Equal("Your videos. Your audience. Your revenue.", hero.Heading);
            Assert.Equal(HeroBg, hero.BackgroundImageKey);
            Assert.Equal(CtaMode.BookCall, hero.Cta!.Mode);
            Assert.Equal(LiveBookCall.Target, hero.Cta.Target); // reused, not invented
        }

        [Fact]
        public void FeatureGrid_has_the_six_reasons()
        {
            var fg = Build().OfType<FeatureGridSection>().Single();
            Assert.Equal("Why creators move to MyHub", fg.Heading);
            Assert.Equal(6, fg.Items.Count);
            Assert.Contains(fg.Items, i => i.Title == "Bandwidth is free");
        }

        [Fact]
        public void VideoShowcase_keeps_the_film_ids()
        {
            var vs = Build().OfType<VideoShowcaseSection>().Single();
            Assert.Equal("See it in action", vs.Heading);
            Assert.Equal(FilmIds, vs.FilmIds);
        }

        [Fact]
        public void Pricing_has_founding_149_and_standard_199_each_with_the_reused_cta()
        {
            var p = Build().OfType<PricingSection>().Single();
            Assert.Equal(2, p.Tiers.Count);
            Assert.Equal("$149", p.Tiers[0].Price);
            Assert.Equal("$199", p.Tiers[1].Price);
            Assert.All(p.Tiers, t => Assert.Equal(LiveBookCall.Target, t.Cta!.Target));
        }

        [Fact]
        public void Faq_has_five_questions_and_the_footnote_richtext_is_present()
        {
            var doc = Build();
            Assert.Equal(5, doc.OfType<FaqSection>().Single().Items.Count);
            Assert.Contains(doc.OfType<RichTextSection>(), r => (r.Body ?? "").Contains("Hosting billed separately"));
        }

        [Fact]
        public void Every_cta_reuses_the_live_target_none_invented()
        {
            var doc = Build();
            var targets = doc.OfType<HeroSection>().Select(h => h.Cta?.Target)
                .Concat(doc.OfType<CtaBannerSection>().Select(b => b.Cta?.Target))
                .Concat(doc.OfType<PricingSection>().SelectMany(p => p.Tiers.Select(t => t.Cta?.Target)))
                .Where(t => t != null);
            Assert.All(targets, t => Assert.Equal(LiveBookCall.Target, t));
        }
    }
}
