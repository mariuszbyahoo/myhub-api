using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>Plain = text and button on the page; Card = raised card with the accent as its border; Band = full-width
    /// strip. Absent = Band, which is how a banner always looked.</summary>
    public enum CtaBannerVariant { Plain, Card, Band }

    /// <summary>Stacked = centred, the button under the text. Inline = text left, button right, wrapping on small screens.</summary>
    public enum CtaBannerLayout { Stacked, Inline }

    /// <summary>
    /// A conversion block: an optional heading, supporting text (<see cref="Subheading"/>) and a single prominent CTA. On
    /// the showcase instance this carries <c>Mode=BookCall</c>; on a creator's landing it carries <c>Mode=Subscribe</c>.
    /// </summary>
    public class CtaBannerSection : Section
    {
        public string? Heading { get; set; }
        public string? Subheading { get; set; }
        public Cta Cta { get; set; } = new Cta();

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CtaBannerVariant? Variant { get; set; }

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CtaBannerLayout? Layout { get; set; }

        /// <summary>A second action drawn as a text link.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Cta? SecondaryCta { get; set; }
    }
}
