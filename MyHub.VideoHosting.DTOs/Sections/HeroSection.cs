using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// Above-the-fold banner: a headline, optional sub-headline, an optional background image (absolute URL or a
    /// path on this site; a gradient is used when absent), and an optional primary CTA.
    /// </summary>
    public class HeroSection : Section
    {
        public string Heading { get; set; } = string.Empty;

        /// <summary>Second line of the title. With it, the first line is drawn outlined and this one solid.</summary>
        public string? TitleSecondLine { get; set; }

        /// <summary>Inline markup allowed (see <see cref="RichTextSection"/>).</summary>
        public string? Subheading { get; set; }
        public string? BackgroundImageKey { get; set; }
        public Cta? Cta { get; set; }
        public string? Badge { get; set; }

        /// <summary>Display text only; the real price lives in <see cref="CourseOfferSection"/>.</summary>
        public string? PriceLabel { get; set; }

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public HeroVariant Variant { get; set; }

        /// <summary>How much of the picture the overlay hides, in percent. Set = the overlay uses the primary colour and
        /// the text the on-primary one, whatever the page background is. Null = the renderer's own scrim.</summary>
        public int? OverlayStrength { get; set; }

        /// <summary>Small line above the title (a category, a status).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Eyebrow { get; set; }

        /// <summary>A second action drawn as a text link next to the primary button.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Cta? SecondaryCta { get; set; }

        /// <summary>Null = the legacy rule: outlined first line when <see cref="TitleSecondLine"/> is set, else solid.</summary>
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HeroTitleStyle? TitleStyle { get; set; }

        /// <summary>An optional picture drawn with the text.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HeroMedia? Media { get; set; }
    }

    public enum HeroTitleStyle { Solid, Outline }

    public class HeroMedia
    {
        public string ImageUrl { get; set; } = string.Empty;
        public string Alt { get; set; } = string.Empty;
    }

    /// <summary>Letter = text only: a title and an accent-barred subheading, no picture.</summary>
    public enum HeroVariant { Default, Letter }
}
