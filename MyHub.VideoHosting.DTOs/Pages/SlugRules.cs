using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>
    /// URL-safety rules for the two page fields that become URL segments — the page Slug (/p/:slug) and the
    /// NavCategory (/p/:category/:slug). Allowed = lowercase Latin letters, digits, '-' and '_'. No spaces,
    /// diacritics, or other punctuation. Lowercase-only on purpose: slugs are globally unique, so allowing
    /// case would invite collisions.
    /// </summary>
    public static class SlugRules
    {
        public const string Message = "slug/category may contain only a-z, 0-9, - and _";

        private static readonly Regex Allowed = new("^[a-z0-9_-]+$", RegexOptions.Compiled);

        /// <summary>A valid URL segment: non-empty, only a-z 0-9 - _.</summary>
        public static bool IsValidSlug(string? value) =>
            !string.IsNullOrEmpty(value) && Allowed.IsMatch(value);

        /// <summary>A valid OPTIONAL category: null/empty (= no category) OR a valid segment.</summary>
        public static bool IsValidCategoryOrEmpty(string? value) =>
            string.IsNullOrEmpty(value) || Allowed.IsMatch(value);

        /// <summary>
        /// Normalize free text into a valid slug: lowercase → strip diacritics (ą→a, ę→e) → whitespace to
        /// '-' → drop disallowed chars → collapse repeated '-' → trim leading/trailing '-'. Returns "" when
        /// nothing survives. (Provided for any auto-derive path; the create endpoint validates + rejects.)
        /// </summary>
        public static string Slugify(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;

            var lowered = input.Trim().ToLowerInvariant();
            // 'ł' has NO NFD decomposition (it's a distinct letter, not l+mark), so map it explicitly —
            // otherwise it would be dropped rather than folded to 'l'.
            lowered = lowered.Replace("ł", "l");
            // Decompose so diacritics become separate combining marks, then drop those marks.
            var decomposed = lowered.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                    sb.Append(ch);
            }
            var s = sb.ToString().Normalize(NormalizationForm.FormC);

            s = Regex.Replace(s, @"\s+", "-");        // whitespace -> '-'
            s = Regex.Replace(s, @"[^a-z0-9_-]", ""); // drop anything still disallowed
            s = Regex.Replace(s, "-{2,}", "-");        // collapse repeated hyphens
            return s.Trim('-');
        }
    }
}
