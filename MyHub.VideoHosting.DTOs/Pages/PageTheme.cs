using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyHub.VideoHosting.DTOs.Settings;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>Landing = logo-only header and a narrow column. The footer stays in both.</summary>
    public enum PageLayout { Standard, Landing }

    /// <summary>
    /// A page's own look: a preset, token overrides, or both. Written as CSS variables on the page container, so it
    /// never reaches the rest of the site. The same whitelist as the instance's branding (<see cref="BrandingPolicy"/>).
    /// </summary>
    public class PageTheme
    {
        public string? Preset { get; set; }
        public Dictionary<string, string>? Tokens { get; set; }

        [JsonIgnore]
        public bool IsEmpty => string.IsNullOrEmpty(Preset) && (Tokens == null || Tokens.Count == 0);

        /// <summary>The preset registry, the same one as the client's <c>branding/presets.js</c>.</summary>
        public static readonly IReadOnlyDictionary<string, Dictionary<string, string>> Presets =
            ContractResource.Read<Dictionary<string, Dictionary<string, string>>>("theme-presets.json");

        /// <summary>Null when the theme may be saved, else a message naming the field.</summary>
        public static string? Validate(PageTheme? theme)
        {
            if (theme == null) return null;
            if (!string.IsNullOrEmpty(theme.Preset) && !Presets.ContainsKey(theme.Preset))
                return $"theme.preset must be one of: {string.Join(", ", Presets.Keys)}.";
            foreach (var (name, value) in theme.Tokens ?? new())
            {
                if (!BrandingPolicy.IsCanonicalToken(name)) return $"theme.tokens: {name} is not a theme token.";
                if (!BrandingPolicy.IsValidTokenValue(name, value)) return $"theme.tokens: {name} has a value that is not allowed.";
            }
            return null;
        }

        /// <summary>The variables to write on the page container. Checked again here: the column can be edited by hand.</summary>
        public static IReadOnlyDictionary<string, string> Resolve(PageTheme? theme)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (theme == null) return result;
            if (theme.Preset != null && Presets.TryGetValue(theme.Preset, out var preset))
                foreach (var (name, value) in preset) result[name] = value;
            foreach (var (name, value) in theme.Tokens ?? new())
                if (BrandingPolicy.IsCanonicalToken(name) && BrandingPolicy.IsValidTokenValue(name, value)) result[name] = value;
            return result;
        }
    }

    /// <summary>The JSON files shared with the client (<c>DTOs/Contract</c>), embedded in this assembly.</summary>
    public static class ContractResource
    {
        public static T Read<T>(string name)
        {
            using var stream = typeof(ContractResource).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded contract file '{name}' is missing.");
            return JsonSerializer.Deserialize<T>(stream, JsonSerializerOptions.Web)!;
        }
    }
}
