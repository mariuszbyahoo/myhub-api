using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>A pricing table — an optional heading + N tiers, each a name, price, optional period, a
    /// feature list, and an optional CTA (resolved through the same L2 CtaLinkResolver).</summary>
    public class PricingSection : Section
    {
        public string? Heading { get; set; }
        public List<PricingTier> Tiers { get; set; } = new();
    }

    public class PricingTier
    {
        public string Name { get; set; } = string.Empty;
        public string Price { get; set; } = string.Empty;
        public string? Period { get; set; }
        public List<string> Features { get; set; } = new();
        public Cta? Cta { get; set; }
    }
}
