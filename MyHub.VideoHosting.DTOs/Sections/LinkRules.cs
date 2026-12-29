using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// The one set of URL checks for page documents. New section types are checked strictly (<see cref="IsLink"/>,
    /// <see cref="IsImage"/>); older ones only refuse <see cref="IsUnsafe"/>, so drafts saved before the rule existed
    /// still save. Renderers apply the same checks again before writing an href or src.
    /// </summary>
    public static class LinkRules
    {
        public const string LinkMessage = "must be an absolute http(s) URL or a path on this site.";
        public const string HttpMessage = "must be an absolute http(s) URL.";
        public const string ImageMessage = "must be an https URL or a path on this site.";

        private static readonly Regex Scheme = new("^(javascript|vbscript|data|file|blob|about):", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Anchor = new(@"^[a-z0-9_-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>TRUE for an absolute http(s) URL without credentials. Whitespace and control characters are
        /// refused rather than trimmed: browsers strip them, which is how "java\nscript:" gets through.</summary>
        public static bool IsHttpUrl(string? url) =>
            !string.IsNullOrEmpty(url)
            && !HasBlanks(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var u)
            && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
            && url.StartsWith(u.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(u.UserInfo);

        /// <summary>TRUE for "/x". Never "//host" or "/\host": browsers read both as another site.</summary>
        public static bool IsSitePath(string? url) =>
            !string.IsNullOrEmpty(url) && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal)
            && !url.Contains('\\') && !HasBlanks(url);

        public static bool IsLink(string? url) => IsHttpUrl(url) || IsSitePath(url);

        public static bool IsImage(string? url) =>
            IsSitePath(url) || (IsHttpUrl(url) && url!.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        /// <summary>An image that may also be written inside a CSS url('...').</summary>
        public static bool IsCssImage(string? url) =>
            (IsSitePath(url) || IsHttpUrl(url)) && url!.IndexOfAny(new[] { '\'', '"', '(', ')', '\\' }) < 0;

        /// <summary>TRUE when a browser would run or inline the value instead of navigating. Blank is not unsafe.</summary>
        public static bool IsUnsafe(string? url, bool image = false)
        {
            if (string.IsNullOrEmpty(url)) return false;
            // What a browser does before it looks for the scheme.
            var seen = new string(url.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());
            if (image && seen.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return false;
            return Scheme.IsMatch(seen);
        }

        public static bool IsAnchor(string? id) => id != null && Anchor.IsMatch(id);

        private static bool HasBlanks(string url) => url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }
}
