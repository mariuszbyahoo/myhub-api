using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The branding rules in ONE place: which design tokens may be overridden, what a token value may look
    /// like, and where an asset may be served from. Pure functions over the settings model — no HTTP, no DB
    /// — mirroring the <see cref="WebAnalyticsPolicy"/> shape.
    ///
    /// <para>
    /// ⚠ This is a SECURITY BOUNDARY, not form validation. Token values are written into the DOM as CSS
    /// custom properties and asset URLs into <c>src</c>/<c>href</c>/<c>background-image</c>. A custom
    /// property carrying <c>url(https://attacker/…)</c> becomes a live exfiltration channel the moment any
    /// rule uses that property in <c>background-image</c>, so <c>url(</c> is refused outright, in any casing,
    /// before any shape check runs. Values are whitelisted by SHAPE rather than blacklisted by content:
    /// anything not matching a known-harmless form is rejected.
    /// </para>
    /// </summary>
    public static class BrandingPolicy
    {
        /// <summary>Machine-readable 400 code for a token value outside the whitelisted shapes. The admin
        /// SPA's adminApi.js maps <c>body.code</c> to field copy, so these strings are a CONTRACT.</summary>
        public const string TokenInvalidCode = "branding-token-invalid";

        /// <summary>Machine-readable 400 code for a token name outside the canonical set.</summary>
        public const string UnknownTokenCode = "branding-unknown-token";

        /// <summary>Machine-readable 400 code for an asset URL that is neither on this instance's own
        /// R2/CDN host nor a relative path.</summary>
        public const string AssetUrlInvalidCode = "branding-asset-url-invalid";

        /// <summary>Machine-readable 400 code for a start language that is not a lowercase ISO 639-1 code.</summary>
        public const string DefaultLanguageInvalidCode = "branding-default-language-invalid";

        /// <summary>Validation code: the footer CTA has no text, too long a text, or an address that is not http(s).</summary>
        public const string FooterCtaInvalidCode = "branding-footer-cta-invalid";

        public const int MaxFooterCtaTextLength = 80;

        /// <summary>Longest token value accepted. Every legitimate form (an 8-digit hex, an oklch() triple, a
        /// short font stack) fits comfortably; the cap bounds what a value can smuggle.</summary>
        public const int MaxTokenValueLength = 64;

        /// <summary>Longest asset URL accepted.</summary>
        public const int MaxAssetUrlLength = 2048;

        /// <summary>
        /// The canonical token set — exactly the <c>--c-*</c> and <c>--font-*</c> custom properties the SPA declares in
        /// ClientApp <c>src/branding/myhub.css</c>. An override for any other name is refused: at best it
        /// does nothing, at worst it targets a property some later rule starts reading. Adding a token to
        /// the stylesheet means adding it here too.
        /// </summary>
        public static readonly IReadOnlyCollection<string> CanonicalTokens = new HashSet<string>(StringComparer.Ordinal)
        {
            // semantic roles
            "--c-primary", "--c-gold", "--c-gold-hover", "--c-error", "--c-warning", "--c-success", "--c-info",
            // surfaces
            "--c-surface-0", "--c-surface-1", "--c-surface-2",
            // borders
            "--c-border", "--c-border-2",
            // text ramp
            "--c-text", "--c-text-1", "--c-text-2", "--c-text-3",
            // text on coloured fills
            "--c-on-gold", "--c-on-gold-label", "--c-on-error", "--c-on-success", "--c-on-primary",
            // font stacks: short display headings, and everything else
            "--font-display", "--font-body",
        };

        private const string FontTokenPrefix = "--font-";

        // A number with an optional CSS unit — the building block of every colour-function argument.
        private const string Number = @"[+-]?(?:\d+(?:\.\d+)?|\.\d+)(?:%|deg|rad|grad|turn)?";
        private const string Arg = "(?:" + Number + "|none)";
        // Up to four arguments separated by commas, whitespace or the modern-syntax alpha slash. No nested
        // parentheses are possible, so no var()/calc()/url() can ride inside a colour function.
        private const string Args = @"\s*" + Arg + @"(?:\s*[,/]?\s*" + Arg + @"){0,3}\s*";
        // A font family: a bare identifier run (letters, digits, spaces, hyphens) or a quoted name.
        private const string Family = @"(?:[a-z][a-z0-9 -]*|""[a-z0-9 -]+""|'[a-z0-9 -]+')";

        private const string FontStack = Family + @"(?:\s*,\s*" + Family + "){0,5}";

        private static readonly Regex FontStackValue = new(
            "^" + FontStack + "$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex TokenValue = new(
            "^(?:" +
            // #rgb, #rrggbb, #rrggbbaa
            "#(?:[0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})" +
            // rgb() rgba() hsl() hsla() oklch()
            "|(?:rgba?|hsla?|oklch)\\(" + Args + "\\)" +
            // plain lengths with units (and a bare zero)
            @"|[+-]?(?:\d+(?:\.\d+)?|\.\d+)(?:px|rem|em|%|vh|vw|vmin|vmax|ch|ex|pt)|0" +
            // a small font stack
            "|" + FontStack +
            ")$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // Characters that end a declaration, open/close a block or a tag, or start a CSS escape (a backslash
        // escape could otherwise spell "url(" without the literal letters). Checked on the raw value.
        private static readonly char[] ForbiddenTokenChars = { ';', '{', '}', '<', '>', '\\' };

        // A relative asset path: rooted, but NOT "//host" or "/\host" (both are protocol-relative — a
        // third-party origin in disguise), and only URL-safe characters, so nothing can break out of a
        // quoted attribute or a CSS url().
        private static readonly Regex RelativePath = new(
            @"^/(?![/\\])[A-Za-z0-9\-._~/%?=&+]*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex SafeAbsoluteUrl = new(
            @"^https://[A-Za-z0-9\-._~/%?=&+:]+$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Validates the branding slice on the WRITE path. Returns the machine-readable error code, or null
        /// when the slice is acceptable. <paramref name="assetBaseUrl"/> is this instance's own R2/CDN
        /// delivery base (Storage:R2:PublicBaseUrl); when it is not configured only relative asset paths are
        /// accepted. Nothing is coerced — an operator must see the refusal.
        /// </summary>
        public static string? Validate(MyHubSettingsModel model, string? assetBaseUrl)
        {
            // An absent slice is the default slice: every existing admin panel PUTs a model that predates
            // branding, and it must keep saving.
            var branding = model?.Branding;
            if (branding == null) return null;

            foreach (var (name, value) in branding.TokenOverrides ?? new Dictionary<string, string>())
            {
                if (!IsCanonicalToken(name)) return UnknownTokenCode;
                if (!IsValidTokenValue(name, value)) return TokenInvalidCode;
            }

            foreach (var url in AssetUrls(branding))
            {
                if (!IsValidAssetUrl(url, assetBaseUrl)) return AssetUrlInvalidCode;
            }

            if (!string.IsNullOrEmpty(branding.DefaultLanguage) && !LanguagePolicy.IsValidCode(branding.DefaultLanguage))
                return DefaultLanguageInvalidCode;

            if (branding.Footer?.Cta != null && !IsValidFooterCta(branding.Footer.Cta)) return FooterCtaInvalidCode;

            return null;
        }

        /// <summary>TRUE when <paramref name="name"/> is one of the canonical tokens (exact, case-sensitive —
        /// CSS custom property names are case-sensitive).</summary>
        public static bool IsCanonicalToken(string? name) =>
            name != null && CanonicalTokens.Contains(name);

        /// <summary>TRUE for the <c>--font-*</c> tokens, which take a font stack and nothing else.</summary>
        public static bool IsFontToken(string? name) =>
            name != null && name.StartsWith(FontTokenPrefix, StringComparison.Ordinal);

        /// <summary>
        /// <see cref="IsValidTokenValue(string?)"/> narrowed by the token's kind: a font token accepts only a
        /// font stack, so a colour or a length cannot silently switch a page back to the browser's font.
        /// </summary>
        public static bool IsValidTokenValue(string? name, string? value) =>
            IsValidTokenValue(value) && (!IsFontToken(name) || FontStackValue.IsMatch(value!));

        /// <summary>
        /// TRUE when <paramref name="value"/> is safe to write into a CSS custom property. Order matters only
        /// for readability — every check is a hard refusal — but <c>url(</c> goes first because it is the one
        /// rule this whole policy exists for.
        /// </summary>
        public static bool IsValidTokenValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (value.Contains("url(", StringComparison.OrdinalIgnoreCase)) return false;
            if (value.Length > MaxTokenValueLength) return false;
            if (value.Any(char.IsControl)) return false;
            if (value.IndexOfAny(ForbiddenTokenChars) >= 0) return false;
            return TokenValue.IsMatch(value);
        }

        /// <summary>
        /// TRUE when <paramref name="url"/> is unset, a relative path, or an absolute https:// URL on the SAME
        /// host (and port) as <paramref name="assetBaseUrl"/>. Never an arbitrary third-party origin: a
        /// branding asset loads for every anonymous visitor, so a foreign host would be a tracking beacon.
        /// </summary>
        public static bool IsValidAssetUrl(string? url, string? assetBaseUrl)
        {
            if (url == null || url.Length == 0) return true; // unset — the preset's own asset
            if (url.Length > MaxAssetUrlLength) return false;
            if (RelativePath.IsMatch(url)) return true;

            if (!SafeAbsoluteUrl.IsMatch(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var asset)) return false;
            if (!string.IsNullOrWhiteSpace(asset.UserInfo)) return false;

            var own = OwnAssetOrigin(assetBaseUrl);
            if (own == null) return false; // no CDN configured — only relative paths are acceptable
            return string.Equals(asset.Host, own.Host, StringComparison.OrdinalIgnoreCase)
                   && asset.Port == own.Port;
        }

        /// <summary>
        /// The branding slice as it may be served ANONYMOUSLY. Deliberately defensive rather than redundant
        /// with <see cref="Validate"/>: Validate guards the PUT path, but the settings blob is jsonb that an
        /// operator can hand-edit and provisioning writes directly, so a <c>url(</c> token or a foreign asset
        /// is reachable without passing the controller. Anything that would fail validation is DROPPED here
        /// (the SPA falls back to the preset) instead of being handed to every visitor's browser.
        /// </summary>
        public static BrandingModel ForPublic(BrandingModel? branding, string? assetBaseUrl)
        {
            var source = branding ?? new BrandingModel();
            string? Asset(string? url) => IsValidAssetUrl(url, assetBaseUrl) ? url : null;

            return new BrandingModel
            {
                SiteName = source.SiteName,
                LogoUrl = Asset(source.LogoUrl),
                FaviconUrl = Asset(source.FaviconUrl),
                AppleTouchIconUrl = Asset(source.AppleTouchIconUrl),
                OgImageUrl = Asset(source.OgImageUrl),
                HeroImageUrl = Asset(source.HeroImageUrl),
                HeroImageMobileUrl = Asset(source.HeroImageMobileUrl),
                DefaultLanguage = LanguagePolicy.IsValidCode(source.DefaultLanguage) ? source.DefaultLanguage : null,
                ThemePreset = string.IsNullOrWhiteSpace(source.ThemePreset)
                    ? BrandingModel.DefaultThemePreset
                    : source.ThemePreset,
                TokenOverrides = (source.TokenOverrides ?? new Dictionary<string, string>())
                    .Where(t => IsCanonicalToken(t.Key) && IsValidTokenValue(t.Key, t.Value))
                    .ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal),
                Layout = source.Layout ?? new LayoutModel(),
                // An invalid CTA becomes "none": the built-in one must not reappear on a tenant's site.
                Footer = source.Footer == null ? null : new FooterModel
                {
                    Cta = source.Footer.Cta != null && IsValidFooterCta(source.Footer.Cta) ? source.Footer.Cta : null
                },
                StringOverrides = source.StringOverrides
            };
        }

        private static bool IsValidFooterCta(FooterCta cta) =>
            !string.IsNullOrWhiteSpace(cta.Text) && cta.Text.Length <= MaxFooterCtaTextLength && LinkRules.IsHttpUrl(cta.Url);

        private static IEnumerable<string?> AssetUrls(BrandingModel branding)
        {
            yield return branding.LogoUrl;
            yield return branding.FaviconUrl;
            yield return branding.AppleTouchIconUrl;
            yield return branding.OgImageUrl;
            yield return branding.HeroImageUrl;
            yield return branding.HeroImageMobileUrl;
        }

        private static Uri? OwnAssetOrigin(string? assetBaseUrl) =>
            !string.IsNullOrWhiteSpace(assetBaseUrl)
            && Uri.TryCreate(assetBaseUrl.Trim(), UriKind.Absolute, out var own)
            && !string.IsNullOrEmpty(own.Host)
                ? own
                : null;
    }
}
