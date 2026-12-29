using System;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The web-analytics config rules in ONE place: what a valid Umami configuration is, and when the
    /// beacon counts as enabled. Pure functions over the settings model — no HTTP, no DB — so the
    /// controller, the public projection and the tests all read the same rule rather than three
    /// re-implementations that can drift. Mirrors the CoolingOffPolicy shape.
    /// </summary>
    public static class WebAnalyticsPolicy
    {
        /// <summary>Machine-readable 400 code for a host that is not a bare hostname. The admin SPA's
        /// adminApi.js surfaces <c>body.code</c>, so these strings are a CONTRACT — renaming one silently
        /// turns a specific field error into a generic failure in the panel.</summary>
        public const string HostInvalidCode = "web-analytics-host-invalid";

        /// <summary>Machine-readable 400 code for a website id that is not a GUID.</summary>
        public const string WebsiteIdInvalidCode = "web-analytics-websiteid-invalid";

        // A BARE hostname: dot-separated DNS labels, each 1–63 chars, alphanumeric with internal hyphens,
        // 253 chars overall. Everything the ticket calls out is rejected as a side effect of the shape
        // rather than by a list of special cases: a scheme fails on ':' and '/', a path on '/', a query on
        // '?', credentials on '@', an explicit port on ':', and whitespace (leading, trailing or internal)
        // matches no label. A trailing dot is rejected too — it is a legal FQDN but not what an operator
        // pastes out of the Umami UI, and accepting it would put a second spelling of the same host into
        // the script URL. No dot is REQUIRED, so a single-label host (a docker service name, localhost)
        // stays usable on a dev instance.
        private static readonly Regex BareHostname = new(
            @"^(?=.{1,253}$)[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Validates the web-analytics slice of a settings model on the WRITE path. Returns the machine-
        /// readable error code, or null when the slice is acceptable. Nothing is coerced: a host with a
        /// scheme is an error the operator must see, not something silently rewritten behind their back.
        /// <para>
        /// Mode None is always valid regardless of host/websiteId — that is the inert default, and an
        /// instance that has never touched the setting (or one flipped back off, keeping the old values in
        /// the form) must be able to save every OTHER setting without being blocked by this one.
        /// </para>
        /// </summary>
        public static string? Validate(MyHubSettingsModel model)
        {
            if (model == null || model.WebAnalyticsMode != WebAnalyticsMode.Umami) return null;

            // Umami is selected, so both fields are load-bearing: they go straight into the beacon's
            // script URL and data-website-id. Missing is as broken as malformed, and reports the same code.
            if (!IsValidHost(model.WebAnalyticsHost)) return HostInvalidCode;
            if (!IsValidWebsiteId(model.WebAnalyticsWebsiteId)) return WebsiteIdInvalidCode;
            return null;
        }

        /// <summary>True when <paramref name="host"/> is a bare hostname — no scheme, path, query, port or whitespace.</summary>
        public static bool IsValidHost(string? host) =>
            !string.IsNullOrWhiteSpace(host) && BareHostname.IsMatch(host);

        /// <summary>
        /// True when <paramref name="websiteId"/> is a canonical hyphenated UUID. TryParseExact("D")
        /// rather than TryParse: the value is echoed verbatim into the beacon's data-website-id attribute,
        /// and the brace/parenthesis/"N" spellings TryParse also accepts are not what Umami will match.
        /// </summary>
        public static bool IsValidWebsiteId(string? websiteId) =>
            !string.IsNullOrWhiteSpace(websiteId) && Guid.TryParseExact(websiteId, "D", out _);

        /// <summary>
        /// Whether this instance should actually load a beacon: a provider is selected AND both of the
        /// values that provider needs are present. Computed SERVER-SIDE so the SPA reads one boolean
        /// instead of re-deriving the rule (and drifting from it).
        /// <para>
        /// Deliberately defensive rather than redundant with <see cref="Validate"/>. Validate guards the
        /// PUT path, but the settings blob is jsonb an operator can hand-edit, and provisioning writes it
        /// directly — so "Umami with a blank host" is reachable without passing through the controller,
        /// and it must read as OFF rather than emitting a beacon pointed at nothing.
        /// </para>
        /// </summary>
        public static bool IsEnabled(MyHubSettingsModel model) =>
            model != null
            && model.WebAnalyticsMode == WebAnalyticsMode.Umami
            && !string.IsNullOrWhiteSpace(model.WebAnalyticsHost)
            && !string.IsNullOrWhiteSpace(model.WebAnalyticsWebsiteId);
    }
}
