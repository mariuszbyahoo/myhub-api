using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// Validation for <see cref="EmbedSection"/>. An embed URL is accepted only when it is an absolute https
    /// URL whose origin equals an allowlisted prefix's origin AND whose path starts with that prefix's path
    /// (segment-aligned, so "/demo" does not admit "/demo-evil"). No userinfo, no fragments-only tricks:
    /// the URL is parsed, never string-prefix-matched.
    /// </summary>
    public static class EmbedRules
    {
        public const int MinHeight = 300;
        public const int MaxHeight = 2000;
        public const int DefaultHeight = 900;
        public const int MaxTitleLength = 200;

        /// <summary>Returns null when every embed section in <paramref name="sections"/> is valid, else a message.</summary>
        public static string? Validate(IEnumerable<Section> sections, IReadOnlyCollection<string> allowedPrefixes)
        {
            var i = 0;
            foreach (var s in sections)
            {
                if (s is EmbedSection e)
                {
                    var error = ValidateOne(e, allowedPrefixes);
                    if (error != null) return $"Section {i} (embed): {error}";
                }
                i++;
            }
            return null;
        }

        public static string? ValidateOne(EmbedSection e, IReadOnlyCollection<string> allowedPrefixes)
        {
            if (string.IsNullOrWhiteSpace(e.Title)) return "title is required (it is the iframe's accessible name).";
            if (e.Title.Length > MaxTitleLength) return $"title must be at most {MaxTitleLength} characters.";
            if (e.Height < MinHeight || e.Height > MaxHeight) return $"height must be between {MinHeight} and {MaxHeight} px.";
            if (!IsAllowedUrl(e.Url, allowedPrefixes)) return "url is not an allowlisted https embed URL.";
            return null;
        }

        public static bool IsAllowedUrl(string? url, IReadOnlyCollection<string> allowedPrefixes)
        {
            if (string.IsNullOrWhiteSpace(url) || allowedPrefixes.Count == 0) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(u.UserInfo)) return false;
            foreach (var raw in allowedPrefixes)
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var p) || p.Scheme != Uri.UriSchemeHttps) continue;
                if (!string.Equals(u.Host, p.Host, StringComparison.OrdinalIgnoreCase) || u.Port != p.Port) continue;
                var prefixPath = p.AbsolutePath.EndsWith('/') ? p.AbsolutePath : p.AbsolutePath + "/";
                var path = u.AbsolutePath.EndsWith('/') ? u.AbsolutePath : u.AbsolutePath + "/";
                if (path.StartsWith(prefixPath, StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }

    /// <summary>Bound from configuration section "Pages:Embed".</summary>
    public class EmbedOptions
    {
        public const string SectionName = "Pages:Embed";

        /// <summary>Absolute https URL prefixes that embed sections may point at.</summary>
        public List<string> AllowedUrlPrefixes { get; set; } = new();
    }
}
