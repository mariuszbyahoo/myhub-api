using System;
using System.Collections.Generic;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// Builds the /showcase document (the ordered Section[]) of a new instance: what the software is, where its code is, and
    /// a pricing block with blanks for the instance owner's own offer to their members. Pure/deterministic so it can be
    /// unit-tested; the startup content seed applies it once via IPageService.SaveDraft+Publish. Reuses the existing
    /// VideoShowcase film ids, and points the Hero background at the hosted hero image URL.
    /// </summary>
    public static class ShowcaseContentSeed
    {
        /// <summary>Blanks in the style of the legal templates, for the instance owner to replace.</summary>
        public const string PlanNamePlaceholder = "[Your plan]";
        public const string SecondPlanNamePlaceholder = "[Your second plan]";
        public const string PricePlaceholder = "[price]";
        public const string PlanFeaturePlaceholder = "[What members get]";

        public static List<Section> BuildSections(IReadOnlyList<Guid> filmIds, string heroBackgroundUrl)
        {
            Cta GetTheCode() => new Cta { Label = "Get the code", Mode = CtaMode.ExternalUrl, Target = ProjectLinks.ApiRepository };
            PricingTier Plan(string name) => new PricingTier
            {
                Name = name, Price = PricePlaceholder, Period = "mo",
                Features = { PlanFeaturePlaceholder, PlanFeaturePlaceholder },
                Cta = new Cta { Label = "Subscribe", Mode = CtaMode.Subscribe },
            };

            return new List<Section>
            {
                new HeroSection
                {
                    Heading = "Your videos. Your audience. Your revenue.",
                    Subheading = "A free, open-source video platform you run yourself — your own domain, branding, payments, and subscriber list. Independent from any algorithm that can demonetize you overnight.",
                    BackgroundImageKey = heroBackgroundUrl,
                    Cta = GetTheCode(),
                },
                new FeatureGridSection
                {
                    Heading = "What MyHub gives you",
                    Items =
                    {
                        new FeatureItem { Title = "You own it, end to end", Body = "Your domain, your branding, your deployed instance. The database, the files and the Stripe account are yours, not a sub-account on someone else's platform." },
                        new FeatureItem { Title = "No platform in between", Body = "No algorithm and no ad policy between you and the people paying you. You set the rules on your own platform." },
                        new FeatureItem { Title = "Free and open source", Body = "MIT licence. No licence fee and no fee per subscriber. The code is public." },
                        new FeatureItem { Title = "Films on Cloudflare R2", Body = "Uploads are transcoded to adaptive HLS and stored in your own Cloudflare R2 bucket. Playback links are signed." },
                        new FeatureItem { Title = "Payments through Stripe", Body = "Free films, subscriptions and one-time purchases of a film or a collection. Payments can also be switched off." },
                        new FeatureItem { Title = "Your own look", Body = "Branding per instance, an interface in English and Polish, and pages built from ready blocks in the admin panel." },
                    },
                },
                new VideoShowcaseSection
                {
                    Heading = "See it in action",
                    FilmIds = new List<Guid>(filmIds),
                },
                new RichTextSection
                {
                    Heading = "About the software",
                    Body = "This site runs on MyHub, which is free and open source under the MIT licence. Built by [Mariusz Budzisz](" + ProjectLinks.Author + ").\n\n" +
                        "- [API repository](" + ProjectLinks.ApiRepository + ")\n" +
                        "- [Web client repository](" + ProjectLinks.ClientRepository + ")",
                },
                new PricingSection
                {
                    Heading = "Plans",
                    Tiers = { Plan(PlanNamePlaceholder), Plan(SecondPlanNamePlaceholder) },
                },
                // Pricing has no note field -> the footnote is a trailing RichText.
                new RichTextSection
                {
                    Body = "The plans above are blanks for the owner of this site: fill in your own offer to your members, or delete the block.",
                },
                new FaqSection
                {
                    Heading = "Questions",
                    Items =
                    {
                        new FaqItem { Question = "Is it really my platform, or a sub-account on someone else's?", Answer = "Yours. One installation serves one creator, with its own domain, database, storage and Stripe account." },
                        new FaqItem { Question = "How are payments handled?", Answer = "Through Stripe, on the site owner's own account. Payments can also be switched off." },
                        new FaqItem { Question = "What does it cost to run?", Answer = "The software costs nothing. You pay your own providers directly: the server, the domain, the storage, and Stripe's processing fees if you take payments." },
                        new FaqItem { Question = "Are there native mobile and TV apps?", Answer = "No. MyHub runs in the web browser." },
                        new FaqItem { Question = "Who is behind it?", Answer = "One engineer, Mariusz Budzisz. The project is published as is under the MIT licence. You run your own instance, so the server, the content and the data stay with you whatever happens to the project." },
                    },
                },
                new CtaBannerSection
                {
                    Heading = "Want one for your own audience?",
                    Subheading = "Your domain, your Stripe, your server. Free and open source.",
                    Cta = GetTheCode(),
                },
            };
        }
    }
}
