using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The /showcase content builder is pure/deterministic — the startup seed applies it once via
    // SaveDraft+Publish. These lock the ordered shape, that the page describes the software and carries no MyHub
    // price or booking link, and that the film ids + hero background are carried through.
    public class ShowcaseContentSeedTests
    {
        private static readonly List<Guid> FilmIds = new() { Guid.Parse("146f9987-b655-4449-8df6-7bf39ed76f0a") };
        private const string HeroBg = "https://myhub.com.pl/hero-myhub-bg.png";

        private static List<Section> Build() => ShowcaseContentSeed.BuildSections(FilmIds, HeroBg);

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
        public void Hero_carries_heading_background_and_the_link_to_the_code()
        {
            var hero = Build().OfType<HeroSection>().Single();
            Assert.Equal("Your videos. Your audience. Your revenue.", hero.Heading);
            Assert.Equal(HeroBg, hero.BackgroundImageKey);
            Assert.Equal(CtaMode.ExternalUrl, hero.Cta!.Mode);
            Assert.Equal(ProjectLinks.ApiRepository, hero.Cta.Target);
        }

        [Fact]
        public void FeatureGrid_has_six_items_and_names_the_licence()
        {
            var fg = Build().OfType<FeatureGridSection>().Single();
            Assert.Equal("What MyHub gives you", fg.Heading);
            Assert.Equal(6, fg.Items.Count);
            Assert.Contains(fg.Items, i => i.Title == "Free and open source" && i.Body.StartsWith("MIT licence"));
        }

        [Fact]
        public void VideoShowcase_keeps_the_film_ids()
        {
            var vs = Build().OfType<VideoShowcaseSection>().Single();
            Assert.Equal("See it in action", vs.Heading);
            Assert.Equal(FilmIds, vs.FilmIds);
        }

        [Fact]
        public void Pricing_has_two_blank_plans_for_the_owners_own_offer()
        {
            var p = Build().OfType<PricingSection>().Single();
            Assert.Equal(new[] { "[Your plan]", "[Your second plan]" }, p.Tiers.Select(t => t.Name));
            Assert.All(p.Tiers, t =>
            {
                Assert.Equal("[price]", t.Price);
                Assert.Equal(CtaMode.Subscribe, t.Cta!.Mode); // the members' subscription on this instance
                Assert.Null(t.Cta.Target);
            });
        }

        [Fact]
        public void Faq_has_five_questions_and_the_footnote_richtext_is_present()
        {
            var doc = Build();
            Assert.Equal(5, doc.OfType<FaqSection>().Single().Items.Count);
            Assert.Contains(doc.OfType<RichTextSection>(), r => (r.Body ?? "").Contains("blanks for the owner"));
        }

        [Fact]
        public void The_text_links_to_both_repositories_and_the_author()
        {
            var body = Build().OfType<RichTextSection>().Single(r => r.Heading == "About the software").Body!;
            Assert.Contains($"]({ProjectLinks.ApiRepository})", body);
            Assert.Contains($"]({ProjectLinks.ClientRepository})", body);
            Assert.Contains($"[Mariusz Budzisz]({ProjectLinks.Author})", body);
        }

        [Fact]
        public void The_page_has_no_price_offer_or_booking_link()
        {
            var doc = Build();
            var json = JsonSerializer.Serialize(doc, SectionJson.Options);
            foreach (var word in new[] { "$", "flat price", "locked", "founding", "billed", "book a call", "calendly" })
                Assert.DoesNotContain(word, json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Without_films_the_page_still_has_every_section_and_can_be_saved()
        {
            var doc = ShowcaseContentSeed.BuildSections(new List<Guid>(), HeroBg);
            Assert.Equal(Build().Select(s => s.GetType()), doc.Select(s => s.GetType()));
            Assert.Empty(doc.OfType<VideoShowcaseSection>().Single().FilmIds);
            Assert.Null(SectionRules.Validate(doc));
        }

        [Fact]
        public void The_film_list_is_a_copy_so_a_later_change_to_the_input_does_not_reach_the_page()
        {
            var ids = new List<Guid>(FilmIds);
            var doc = ShowcaseContentSeed.BuildSections(ids, HeroBg);
            ids.Clear();
            Assert.Equal(FilmIds, doc.OfType<VideoShowcaseSection>().Single().FilmIds);
        }
    }
}
