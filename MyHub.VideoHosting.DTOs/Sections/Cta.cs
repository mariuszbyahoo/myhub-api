namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// Call-to-action value object, embeddable in Hero / CtaBanner (and later Pricing). The
    /// <see cref="Mode"/> decides behaviour; <see cref="Target"/> is the URL for ExternalUrl/BookCall,
    /// and <see cref="SectionAnchor"/> is the element id for ScrollToSection. In L1 every mode renders
    /// as an anchor to Target (or #SectionAnchor); L2 replaces Subscribe/Register/BookCall with the
    /// real auth/payment/Calendly paths without touching the section engine.
    /// </summary>
    public class Cta
    {
        public string Label { get; set; } = string.Empty;
        public CtaMode Mode { get; set; } = CtaMode.ExternalUrl;
        public string? Target { get; set; }
        public string? SectionAnchor { get; set; }
    }
}
