using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>Surface behind a section. Card = raised surface with a hairline border; Band = full-width strip;
    /// AccentCard = card with the accent colour as its border.</summary>
    public enum SectionBackground { None, Card, Band, AccentCard }

    public enum SectionPadding { Compact, Normal, Spacious }

    public enum SectionAlign { Left, Center }

    public enum SectionWidth { Narrow, Normal, Wide }

    /// <summary>
    /// Presentation options every section may carry. Each field is optional: absent = the renderer's token look, so a
    /// document stored before this class existed reads and draws unchanged. Colours are never set here: they come from
    /// the instance's branding tokens.
    /// </summary>
    public class SectionStyle
    {
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SectionBackground? Background { get; set; }

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SectionPadding? Padding { get; set; }

        /// <summary>Text alignment. Absent = what the section type does by default (a hero is centred, a grid is not).</summary>
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SectionAlign? Align { get; set; }

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SectionWidth? Width { get; set; }

        [JsonIgnore]
        public bool IsEmpty => Background == null && Padding == null && Align == null && Width == null;
    }
}
