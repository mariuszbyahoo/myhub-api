using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.Net.Http.Headers;

namespace MyHub.VideoHosting.API.Helpers
{
    public interface IEntryNoticeRenderer
    {
        /// <summary>TRUE when the notice is switched on, i.e. when any HTML that embeds it depends on the
        /// visitor's cookie and must not be shared-cached.</summary>
        bool IsEnabled();

        /// <summary>The overlay fragment for this request, or the EMPTY STRING when the notice is off or
        /// the visitor has acknowledged the current version.</summary>
        string Render(HttpRequest request);

        /// <summary>The server output-cache key part for a page that embeds the fragment: everything
        /// <see cref="Render"/> varies on, and nothing else.</summary>
        string CacheVaryKey(HttpRequest request);
    }

    /// <summary>
    /// KAN-136 (B12a): the ONE implementation of the entry-notice overlay markup. Two consumers — the
    /// anonymous <c>GET /entry-notice/fragment</c> (pulled into the SPA's index.html by an nginx SSI include)
    /// and the SSR marketing layout — so the notice is in the HTML at first byte on both paths, and a
    /// returning visitor whose <c>entry_notice_ack</c> cookie matches the current version gets nothing.
    /// The button behaviour lives in the client repo's <c>entry-notice.js</c> (KAN-130); the markup shape
    /// below is the contract with it.
    ///
    /// <para>
    /// ⚠ The security surface. Every admin string is HTML-ENCODED here, including a body that a hand-edit
    /// smuggled markup into past <see cref="EntryNoticePolicy.Validate"/> — it renders as visible text,
    /// never as markup. The decline URL is re-checked against <see cref="EntryNoticePolicy.IsValidRedirectUrl"/>
    /// and emitted empty when it fails. The inline style is a constant; nothing from settings reaches it.
    /// </para>
    /// <para>
    /// Not age verification and never named as such (same rule as <see cref="EntryNoticeModel"/>).
    /// </para>
    /// </summary>
    public class EntryNoticeRenderer : IEntryNoticeRenderer
    {
        /// <summary>The acknowledgement cookie the client script sets. Holds the version integer only.</summary>
        public const string AckCookieName = "entry_notice_ack";

        // Last-resort labels for a notice whose title or acknowledge label has no text in ANY language
        // (reachable only by hand-editing an enabled notice). An empty title is never rendered, and an empty
        // acknowledge button would leave the visitor with no way in.
        internal const string FallbackTitle = "Notice";
        internal const string FallbackAcknowledgeLabel = "Continue";

        // Written by us, never built from settings. Correct at first paint with no other CSS loaded: fixed,
        // full-viewport, topmost and opaque, with the page behind locked from scrolling. --c-* tokens with
        // hard fallbacks, no other literal colours. It sits INSIDE #entry-notice so the html{overflow:hidden}
        // rule leaves the document together with the overlay when the visitor acknowledges.
        // KAN-142: every var() must name a BrandingPolicy.CanonicalTokens member, or no instance can rebrand
        // it; each fallback is that token's default in ClientApp src/branding/myhub.css.
        public const string Style =
            "html{overflow:hidden}" +
            "#entry-notice{position:fixed;inset:0;z-index:2147483647;display:flex;overflow:auto;padding:24px;" +
            "background:var(--c-surface-0,#0a1622);color:var(--c-text,#ffffff);" +
            "font-family:\"Segoe UI\",system-ui,-apple-system,Roboto,Helvetica,Arial,sans-serif;line-height:1.6}" +
            "#entry-notice .entry-notice__panel{margin:auto;width:100%;max-width:640px}" +
            "#entry-notice h1{margin:0 0 16px;font-size:1.75rem;line-height:1.2;color:var(--c-text,#ffffff)}" +
            "#entry-notice p{margin:0 0 1em;color:var(--c-text-1,#c5d4e3)}" +
            "#entry-notice button{font:inherit;font-weight:700;margin:8px 12px 0 0;padding:12px 28px;" +
            "border-radius:8px;cursor:pointer;border:1px solid var(--c-border,#1c3049);" +
            "background:transparent;color:var(--c-text,#ffffff)}" +
            "#entry-notice button[data-entry-notice=\"ack\"]{background:var(--c-gold,#f5b60a);" +
            "border-color:var(--c-gold,#f5b60a);color:var(--c-on-gold-label,#1a1a1a)}";

        // Encodes < > & " ' (so the output is safe in text AND in a quoted attribute) but leaves letters of
        // every script alone, so a Polish notice stays readable in view-source.
        private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

        // A blank line — a line holding nothing but whitespace — separates paragraphs.
        private static readonly Regex BlankLine = new(@"\n[ \t]*\n", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly ISettingsService _settings;
        private readonly string _clientBaseUrl;

        public EntryNoticeRenderer(ISettingsService settings, IConfiguration configuration)
        {
            _settings = settings;
            // Same "first origin of the ClientUrl CORS list" rule as SectionRenderer/CtaLinkResolver, so the
            // script resolves whether the HTML is served on the apex or on api. directly.
            _clientBaseUrl = ClientBaseUrl(configuration.GetValue<string>("ClientUrl"));
        }

        public bool IsEnabled() => _settings.Get()?.EntryNotice?.Enabled == true;

        public string Render(HttpRequest request)
        {
            var settings = _settings.Get();
            var notice = settings?.EntryNotice;
            if (notice == null || !notice.Enabled) return string.Empty;
            if (IsAcknowledged(request.Cookies[AckCookieName], notice.Version)) return string.Empty;

            var language = ResolveLanguage(settings, request.Query["lang"], request.Headers.AcceptLanguage);
            return BuildFragment(notice, language, LanguagePolicy.DefaultLanguage(settings), _clientBaseUrl);
        }

        public string CacheVaryKey(HttpRequest request)
        {
            var settings = _settings.Get();
            var notice = settings?.EntryNotice;
            if (notice == null || !notice.Enabled) return "off";
            if (IsAcknowledged(request.Cookies[AckCookieName], notice.Version)) return $"v{notice.Version}:ack";
            return $"v{notice.Version}:{ResolveLanguage(settings, request.Query["lang"], request.Headers.AcceptLanguage)}";
        }

        /// <summary>
        /// TRUE when the acknowledgement cookie holds exactly the current version. Anything else — absent,
        /// non-numeric, an older version — means the notice is shown.
        /// </summary>
        public static bool IsAcknowledged(string? cookieValue, int version)
            => int.TryParse(cookieValue, System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var acknowledged)
               && acknowledged == version;

        /// <summary>
        /// The language to render: <paramref name="queryLanguage"/> when this instance supports it, else the
        /// first supported language in <paramref name="acceptLanguage"/> by quality, else the instance's
        /// DefaultLanguage.
        ///
        /// <para>
        /// The language a visitor chose in the SPA (the .AspNetCore.Culture cookie) is not read here: the notice is
        /// shown before they can choose one. The SSI include forwards the visitor's own Accept-Language.
        /// </para>
        /// </summary>
        public static string ResolveLanguage(MyHubSettingsModel? settings, string? queryLanguage, string? acceptLanguage)
        {
            var supported = LanguagePolicy.SupportedLanguages(settings);

            var requested = LanguagePolicy.NormalizeCode(queryLanguage);
            if (supported.Contains(requested, StringComparer.Ordinal)) return requested;

            if (!string.IsNullOrWhiteSpace(acceptLanguage)
                && StringWithQualityHeaderValue.TryParseList(acceptLanguage.Split(','), out var ranges))
            {
                // OrderByDescending is stable, so equal qualities keep the visitor's own order.
                foreach (var range in ranges.Where(r => (r.Quality ?? 1) > 0).OrderByDescending(r => r.Quality ?? 1))
                {
                    var primary = LanguagePolicy.NormalizeCode(range.Value.Value?.Split('-')[0]);
                    if (supported.Contains(primary, StringComparer.Ordinal)) return primary;
                }
            }

            return LanguagePolicy.DefaultLanguage(settings);
        }

        /// <summary>
        /// The overlay fragment for <paramref name="notice"/> in <paramref name="language"/>. Pure, so the
        /// markup contract and the encoding rules are unit-testable without a request. Each field falls back
        /// independently (requested language, then <paramref name="defaultLanguage"/>, then any language
        /// that has text) — the same <see cref="LocalizedText.Resolve"/> rule announcements use.
        /// </summary>
        public static string BuildFragment(EntryNoticeModel notice, string language, string defaultLanguage, string clientBaseUrl)
        {
            var title = Resolve(notice.Title, language, defaultLanguage);
            if (title.Length == 0) title = FallbackTitle;
            var acknowledge = Resolve(notice.AcknowledgeLabel, language, defaultLanguage);
            if (acknowledge.Length == 0) acknowledge = FallbackAcknowledgeLabel;
            var decline = notice.DeclineLabel == null ? string.Empty : Resolve(notice.DeclineLabel, language, defaultLanguage);
            var body = Resolve(notice.Body, language, defaultLanguage);

            // Defence in depth: EntryNoticePolicy already refused an unsafe redirect on save, but the settings
            // blob is hand-editable jsonb.
            var declineUrl = EntryNoticePolicy.IsValidRedirectUrl(notice.DeclineRedirectUrl)
                ? notice.DeclineRedirectUrl ?? string.Empty
                : string.Empty;

            var html = new StringBuilder();
            html.Append("<div id=\"entry-notice\" role=\"dialog\" aria-modal=\"true\" aria-labelledby=\"entry-notice-title\"")
                .Append(" data-version=\"").Append(notice.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('"')
                .Append(" data-decline-url=\"").Append(Encoder.Encode(declineUrl)).Append("\">\n");
            html.Append("<style>").Append(Style).Append("</style>\n");
            html.Append("<div class=\"entry-notice__panel\">\n");
            html.Append("<h1 id=\"entry-notice-title\">").Append(Encoder.Encode(title)).Append("</h1>\n");
            foreach (var paragraph in Paragraphs(body))
            {
                html.Append("<p>")
                    .Append(string.Join("<br>", paragraph.Split('\n').Select(line => Encoder.Encode(line))))
                    .Append("</p>\n");
            }
            html.Append("<button type=\"button\" data-entry-notice=\"ack\">").Append(Encoder.Encode(acknowledge)).Append("</button>\n");
            if (decline.Length > 0)
                html.Append("<button type=\"button\" data-entry-notice=\"decline\">").Append(Encoder.Encode(decline)).Append("</button>\n");
            html.Append("</div>\n");
            html.Append("</div>\n");
            html.Append("<script src=\"").Append(Encoder.Encode(clientBaseUrl + "/entry-notice.js")).Append("\" defer></script>\n");
            return html.ToString();
        }

        /// <summary>The body split on blank lines, line endings normalized to <c>\n</c>, with surrounding
        /// line breaks trimmed and empty paragraphs dropped.</summary>
        internal static IEnumerable<string> Paragraphs(string body)
            => BlankLine.Split(body.Replace("\r\n", "\n").Replace('\r', '\n'))
                .Select(p => p.Trim('\n'))
                .Where(p => !string.IsNullOrWhiteSpace(p));

        internal static string ClientBaseUrl(string? clientUrl)
            => ((clientUrl ?? string.Empty)
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault() ?? string.Empty)
                .TrimEnd('/');

        private static string Resolve(LocalizedText? text, string language, string defaultLanguage)
            => (text ?? new LocalizedText()).Resolve(language, defaultLanguage).Trim();
    }
}
