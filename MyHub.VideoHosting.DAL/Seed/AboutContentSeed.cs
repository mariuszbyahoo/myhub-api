using System;
using System.Collections.Generic;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// The "about" page of a NEW instance, built from page-engine blocks: an intro beside a live preview of the library,
    /// three linked cards, the promo films, and a closing banner. It describes the software and links to its public code; it
    /// has no names, e-mail addresses or offers. Pure and deterministic so it is unit-tested; the startup seed applies it once via
    /// IPageService.CreatePage + SaveDraft + Publish.
    ///
    /// <para><b>Versions.</b> <see cref="Version"/> is written to the instance settings (AboutSeedVersion) when the page is
    /// seeded. The seed runs only while AboutSeededV1 is false, i.e. on an instance that has never had an about page seeded:
    /// a page seeded by an older version (or edited by its owner) is never touched, whatever <see cref="Version"/> is.
    /// Version 1 was the product-marketing page (no number was stored); 2 had a booking card and a sales banner; 3 is this
    /// one.</para>
    /// </summary>
    public static class AboutContentSeed
    {
        public const int Version = 3;

        public const string Title = "About";
        public const string MetaDescription = "A live look at this video platform: browse the library, see how its pages are built, and get the code.";

        /// <summary>Anchor of the video section; the hero's secondary link scrolls to it.</summary>
        public const string TourAnchor = "tour";

        public static List<Section> BuildSections(IReadOnlyList<Guid> promoFilmIds)
        {
            return new List<Section>
            {
                new ColumnsSection
                {
                    Ratio = ColumnsSection.Ratio32,
                    Gap = ColumnsGap.Large,
                    VerticalAlign = ColumnsVerticalAlign.Center,
                    Columns =
                    {
                        new SectionColumn
                        {
                            Blocks =
                            {
                                new HeroSection
                                {
                                    Eyebrow = "Live showcase",
                                    Heading = "This is a live video platform.",
                                    Subheading = "A real instance, running on its owner's own server, domain and payment account. Look around.",
                                    Cta = new Cta { Label = "Browse the library", Mode = CtaMode.ExternalUrl, Target = "/library" },
                                    SecondaryCta = new Cta { Label = "Watch the tour", Mode = CtaMode.ScrollToSection, SectionAnchor = TourAnchor },
                                    Appearance = new SectionStyle { Align = SectionAlign.Left },
                                },
                            },
                        },
                        new SectionColumn
                        {
                            Blocks = { new LibraryPreviewSection { Heading = "Library", Count = LibraryPreviewSection.DefaultCount } },
                        },
                    },
                },

                new FeatureGridSection
                {
                    Heading = "Three things to do here",
                    Items =
                    {
                        new FeatureItem
                        {
                            Badge = "1",
                            Title = "Watch",
                            Body = "Free films play straight away. Paid ones show the paywall your members would see.",
                            Link = new FeatureLink { Url = "/library", Label = "Open the library" },
                        },
                        new FeatureItem
                        {
                            Badge = "2",
                            Title = "Read the code",
                            Body = "The software behind this site is MyHub: free and open source under the MIT licence.",
                            Link = new FeatureLink { Url = ProjectLinks.ClientRepository, Label = "Web client repository" },
                        },
                        new FeatureItem
                        {
                            Badge = "3",
                            Title = "Pages",
                            Body = "This page was built in the admin panel, from ready blocks, with no code.",
                            Link = new FeatureLink { Url = "/showcase", Label = "View another page" },
                        },
                    },
                },

                new VideoShowcaseSection
                {
                    AnchorId = TourAnchor,
                    Heading = "See it in action",
                    FilmIds = new List<Guid>(promoFilmIds),
                },

                new CtaBannerSection
                {
                    Heading = "Want one for your own audience?",
                    Subheading = "Your domain, your Stripe, your server. Free and open source.",
                    Variant = CtaBannerVariant.Card,
                    Layout = CtaBannerLayout.Inline,
                    Cta = new Cta { Label = "Get the code", Mode = CtaMode.ExternalUrl, Target = ProjectLinks.ApiRepository },
                },
            };
        }
    }
}
