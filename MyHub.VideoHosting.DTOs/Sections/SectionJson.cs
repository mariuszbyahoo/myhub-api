using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// The ONE JsonSerializerOptions shared by BOTH the EF value converter (Page.DraftDoc/PublishedDoc
    /// jsonb ⇄ Section[]) AND the SectionRenderer, so a document round-trips identically wherever it is
    /// read. Web defaults (camelCase) + polymorphic discriminators from the [JsonDerivedType] attributes
    /// on <see cref="Section"/>; enums serialize as strings so the stored jsonb is human-readable and
    /// resilient to enum-reordering. Mirrors SettingsJson.Options.
    /// </summary>
    public static class SectionJson
    {
        public static readonly JsonSerializerOptions Options = Build();

        private static JsonSerializerOptions Build()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            // Postgres jsonb does NOT preserve object key order, so the "type" discriminator won't come
            // back first — and STJ's polymorphic reader requires it first UNLESS this is set. Without it,
            // reading a stored Section[] throws "must specify a type discriminator". (.NET 9+.)
            options.AllowOutOfOrderMetadataProperties = true;
            return options;
        }
    }
}
