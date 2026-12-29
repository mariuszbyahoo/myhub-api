using System.Collections.Generic;
using System.Text.Json;
using MyHub.VideoHosting.DTOs.Pages;

namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>Computed SEO/social metadata for a marketing page's &lt;head&gt;. All URLs use the CLEAN
    /// client host (myhub.com.pl/{slug}) — the shareable/indexable canonical — NOT the api host the SSR
    /// currently serves from. <see cref="OgImage"/> is null unless OgImageKey is a full http(s) URL, so no
    /// broken og:image tag is ever emitted. <see cref="JsonLd"/> is script-embed-safe (STJ's default
    /// encoder escapes &lt;,&gt;,&amp;).</summary>
    public record MarketingSeo(string Title, string? Description, string CanonicalUrl, string? OgImage, string JsonLd, string SiteName);

    public static class MarketingSeoBuilder
    {
        /// <summary>Set (env SHOWCASE_REDIRECT_URL) once /showcase redirects to the marketing site: the canonical of that page.</summary>
        public const string ShowcaseRedirectUrlKey = "Marketing:ShowcaseRedirectUrl";
        private const string ShowcaseSlug = "showcase";

        public static MarketingSeo Build(PublishedPage page, string? clientBaseUrl, string? siteName, string? showcaseRedirectUrl = null)
        {
            var site = string.IsNullOrWhiteSpace(siteName) ? "MyHub" : siteName!;
            var clientBase = (clientBaseUrl ?? string.Empty).TrimEnd('/');
            var canonical = page.Slug == ShowcaseSlug && IsHttpUrl(showcaseRedirectUrl) ? showcaseRedirectUrl!.Trim() : $"{clientBase}/{page.Slug}";
            var ogImage = IsHttpUrl(page.OgImageKey) ? page.OgImageKey : null;
            return new MarketingSeo(page.Title, page.MetaDescription, canonical, ogImage, BuildJsonLd(page, site, clientBase, canonical), site);
        }

        private static bool IsHttpUrl(string? s) =>
            !string.IsNullOrWhiteSpace(s) && (s!.StartsWith("http://") || s.StartsWith("https://"));

        private static string BuildJsonLd(PublishedPage page, string site, string clientBase, string canonical)
        {
            // Null values are conditionally omitted (dictionary values aren't dropped by WhenWritingNull).
            var webPage = new Dictionary<string, object> { ["@type"] = "WebPage", ["name"] = page.Title, ["url"] = canonical };
            if (!string.IsNullOrWhiteSpace(page.MetaDescription)) webPage["description"] = page.MetaDescription!;

            var doc = new Dictionary<string, object>
            {
                ["@context"] = "https://schema.org",
                ["@graph"] = new object[]
                {
                    new Dictionary<string, object> { ["@type"] = "Organization", ["name"] = site, ["url"] = clientBase },
                    new Dictionary<string, object> { ["@type"] = "WebSite", ["name"] = site, ["url"] = clientBase },
                    webPage,
                },
            };
            // Default encoder (NOT UnsafeRelaxed): escapes < > & so the string is safe inside <script>.
            return JsonSerializer.Serialize(doc);
        }
    }
}
