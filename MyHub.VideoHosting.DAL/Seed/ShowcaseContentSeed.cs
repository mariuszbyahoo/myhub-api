using System;
using System.Collections.Generic;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// Builds the /showcase marketing document (the ordered Section[]). Pure/deterministic so it can be
    /// unit-tested; the startup content seed applies it once via IPageService.SaveDraft+Publish. Reuses the
    /// live BookCall CTA (mode + target — read from the existing page, never invented) and the existing
    /// VideoShowcase film ids, and points the Hero background at the hosted hero image URL.
    /// </summary>
    public static class ShowcaseContentSeed
    {
        /// <summary>The booking link of a freshly seeded page: a blank in the style of the legal templates, for the instance
        /// owner to fill in. It stays an http(s) URL, so the page can be saved before that.</summary>
        public const string BookingUrlPlaceholder = "https://calendly.com/[xxx]";

        public static List<Section> BuildSections(Cta bookCall, IReadOnlyList<Guid> filmIds, string heroBackgroundUrl)
        {
            Cta Book() => new Cta { Label = "Book a call", Mode = bookCall.Mode, Target = bookCall.Target };

            return new List<Section>
            {
                new HeroSection
                {
                    Heading = "Your videos. Your audience. Your revenue.",
                    Subheading = "A subscription video platform you actually own — your own domain, branding, payments, and subscriber list. Independent from any algorithm that can demonetize you overnight.",
                    BackgroundImageKey = heroBackgroundUrl,
                    Cta = Book(),
                },
                new FeatureGridSection
                {
                    Heading = "Why creators move to MyHub",
                    Items =
                    {
                        new FeatureItem { Title = "You own it, end to end", Body = "Your domain, your branding, your deployed instance. Your subscribers' data and your Stripe account are yours, not a platform's sub-account. Export everything, any time." },
                        new FeatureItem { Title = "You can't be demonetized", Body = "No algorithm, no ad policy, no platform sitting between you and the people paying you. You set the rules on your own platform." },
                        new FeatureItem { Title = "Flat price, locked for life", Body = "$149/mo for founding clients, $199 after — forever. No per-subscriber fee, no revenue cut. Your bill doesn't grow when you do." },
                        new FeatureItem { Title = "Bandwidth is free", Body = "Built on Cloudflare R2, where streaming egress costs $0. The tens of terabytes your members stream would be thousands a month on other stacks — here it's part of ~$100/mo hosting." },
                        new FeatureItem { Title = "Provider-agnostic payments", Body = "Stripe today, swappable tomorrow. If a processor drops your niche, your platform doesn't go down with it." },
                        new FeatureItem { Title = "Built for you, not a template", Body = "A real instance branded and configured for your catalogue — not a theme you rent on someone else's site." },
                    },
                },
                new VideoShowcaseSection
                {
                    Heading = "See it in action",
                    FilmIds = new List<Guid>(filmIds),
                },
                new RichTextSection
                {
                    Heading = "The math that matters",
                    Body = "Uscreen charges $149/mo plus $1.99 per subscriber. At 3,000 members that's about $6,000 every month. Patreon takes 10% of everything; Vimeo OTT takes $1 per subscriber. Their bill scales with your success. MyHub is $199 flat, forever, plus your own hosting — which runs around $100/mo because bandwidth is free on this stack. Call it roughly $300 all-in at 3,000 subscribers, against their $6,000. The difference stays in your account, not theirs.",
                },
                new PricingSection
                {
                    Heading = "One flat price. Locked for life.",
                    Tiers =
                    {
                        new PricingTier
                        {
                            Name = "Founding", Price = "$149", Period = "mo",
                            Features = { "For the first three clients", "Lifetime-locked — this price never rises for you", "No per-subscriber fee, no revenue cut, ever" },
                            Cta = Book(),
                        },
                        new PricingTier
                        {
                            Name = "Standard", Price = "$199", Period = "mo",
                            Features = { "Flat and lifetime-locked", "No per-subscriber fee, no revenue cut, ever" },
                            Cta = Book(),
                        },
                    },
                },
                // Pricing has no note field -> the price-list footnote is a trailing RichText.
                new RichTextSection
                {
                    Body = "Hosting billed separately at cost — roughly $60–120/mo depending on your library size and viewing hours. That's the whole price list.",
                },
                new FaqSection
                {
                    Heading = "Questions",
                    Items =
                    {
                        new FaqItem { Question = "Is it really my platform, or a sub-account on yours?", Answer = "Yours. Your own domain, your own deployed instance, your own Stripe account and subscriber database. If you ever leave, you take your content, your data, and your audience with you — full export, your domain stays yours." },
                        new FaqItem { Question = "What if a payment processor drops my niche?", Answer = "Payments sit behind a swappable layer. Stripe is the default, but your platform doesn't depend on any single processor's content policy — that's the point of running on your own instance and your own payments." },
                        new FaqItem { Question = "What does hosting actually cost?", Answer = "Roughly $60–120/mo depending on your library size and how much your members watch, billed at cost and separate from the flat fee. Bandwidth — usually the expensive part — is free on this stack, which is why it stays low even at thousands of subscribers." },
                        new FaqItem { Question = "Do you offer native mobile and TV apps?", Answer = "Not today. MyHub is video-platform-first and runs on the web on every device. If native apps are a hard requirement, an established platform may fit you better — ownership, economics, and content freedom are the trade." },
                        new FaqItem { Question = "You're one founder — what if you're not around?", Answer = "You own your instance, your content, your subscriber data, and your cloud accounts — none of it is locked to me. On exit you get a full data export and keep your domain. You are never stranded on infrastructure you don't control." },
                    },
                },
                new CtaBannerSection
                {
                    Heading = "See it running on your own catalogue",
                    Subheading = "A short call is the fastest way to see whether MyHub fits how you sell.",
                    Cta = Book(),
                },
            };
        }
    }
}
