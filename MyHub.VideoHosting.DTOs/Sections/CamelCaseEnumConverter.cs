using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>String enums spelled as in the page contract: "letter", "landing", "external". Goes on the property:
    /// the converter in <see cref="SectionJson.Options"/> outranks one on the type. Numbers are refused.</summary>
    public sealed class CamelCaseEnumConverter : JsonStringEnumConverter
    {
        public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
    }
}
