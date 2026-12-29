using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The about page of a new instance: the structure of the approved design, generic copy, nothing personal.
    public class AboutContentSeedTests
    {
        private static readonly List<Guid> FilmIds = new() { Guid.Parse("146f9987-b655-4449-8df6-7bf39ed76f0a") };
        private static List<Section> Build() => AboutContentSeed.BuildSections(FilmIds);

        [Fact]
        public void The_page_is_columns_then_cards_then_the_tour_then_a_banner()
        {
            Assert.Equal(new[] { typeof(ColumnsSection), typeof(FeatureGridSection), typeof(VideoShowcaseSection), typeof(CtaBannerSection) },
                Build().Select(s => s.GetType()).ToArray());
        }

        [Fact]
        public void The_first_row_is_an_intro_beside_a_live_library_preview()
        {
            var columns = Build().OfType<ColumnsSection>().Single();
            Assert.Equal(ColumnsSection.Ratio32, columns.Ratio);
            var hero = Assert.IsType<HeroSection>(Assert.Single(columns.Columns[0].Blocks));
            Assert.NotNull(hero.Eyebrow);
            Assert.Equal("/library", hero.Cta!.Target);
            Assert.Equal(CtaMode.ScrollToSection, hero.SecondaryCta!.Mode);
            Assert.Equal(AboutContentSeed.TourAnchor, hero.SecondaryCta.SectionAnchor);
            var preview = Assert.IsType<LibraryPreviewSection>(Assert.Single(columns.Columns[1].Blocks));
            Assert.Equal(LibraryPreviewSection.DefaultCount, preview.Count);
        }

        [Fact]
        public void The_secondary_link_points_at_the_video_section_which_has_that_anchor()
        {
            var tour = Build().OfType<VideoShowcaseSection>().Single();
            Assert.Equal(AboutContentSeed.TourAnchor, tour.AnchorId);
            Assert.Equal(FilmIds, tour.FilmIds);
        }

        [Fact]
        public void There_are_three_linked_cards_and_the_banner_is_an_inline_card()
        {
            var grid = Build().OfType<FeatureGridSection>().Single();
            Assert.Equal(3, grid.Items.Count);
            Assert.All(grid.Items, i => { Assert.NotNull(i.Badge); Assert.NotNull(i.Link); });
            var banner = Build().OfType<CtaBannerSection>().Single();
            Assert.Equal(CtaBannerVariant.Card, banner.Variant);
            Assert.Equal(CtaBannerLayout.Inline, banner.Layout);
        }

        [Fact]
        public void The_page_can_be_saved_and_has_no_personal_data_or_payment_test_note()
        {
            var doc = Build();
            Assert.Null(SectionRules.Validate(doc));
            var json = JsonSerializer.Serialize(doc, SectionJson.Options);
            Assert.DoesNotContain("@", json);                                  // no e-mail address
            foreach (var word in new[] { "linkedin", "calendly", "4242", "myhub", "stripe" })
                Assert.DoesNotContain(word, json, StringComparison.OrdinalIgnoreCase);
            Assert.True(LinkRules.IsHttpUrl(AboutContentSeed.BookingUrlPlaceholder));
            Assert.True(LinkRules.IsHttpUrl(AboutContentSeed.GetStartedUrlPlaceholder));
        }

        [Fact]
        public void The_seeded_document_survives_a_stored_round_trip()
        {
            var json = JsonSerializer.Serialize(Build(), SectionJson.Options);
            var back = JsonSerializer.Deserialize<List<Section>>(json, SectionJson.Options)!;
            Assert.Equal(json, JsonSerializer.Serialize(back, SectionJson.Options));
        }

        [Fact]
        public void The_version_is_two_and_the_old_page_had_none()
        {
            Assert.Equal(2, AboutContentSeed.Version);
            Assert.Equal(0, new MyHub.VideoHosting.DTOs.Settings.MyHubSettingsModel().AboutSeedVersion);
        }

        [Fact]
        public void No_playback_token_or_secret_is_ever_built_into_the_doc()
        {
            // The doc holds only content + a film id; playback is fetched client-side by the island.
            var json = JsonSerializer.Serialize(Build(), SectionJson.Options);
            Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".m3u8", json);
        }
    }
}
