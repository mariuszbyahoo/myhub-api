using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// Account UI config (RR-API-10, design §2.1). Bound once at startup through <see cref="Read"/>, which
    /// also validates it and throws, naming the offending key, so a misconfigured instance refuses to boot
    /// (same fail-fast style as <c>JwtSigningKey</c>). Env vars: <c>Auth__SpaBaseUrl</c>, <c>Auth__SpaLoginPath</c>,
    /// <c>Auth__LoginChallengeLifetimeMinutes</c>, <c>Auth__RegistrableDomain</c>.
    /// <para>
    /// KAN-250: the SPA <c>/account/...</c> screens, backed by the <c>/account</c> JSON API, are the only account UI, so
    /// the checks below run in EVERY environment (the only Development relaxation is <c>RegistrableDomain=localhost</c>):
    /// <list type="bullet">
    /// <item>the retired switches <c>Auth:UiMode</c> and <c>Auth:AccountApi:Enabled</c> may be absent or keep their
    /// final values (<c>Spa</c> / <c>true</c>); anything else asks for the removed Razor UI and is refused, so an
    /// instance that was never switched does not silently change its UI;</item>
    /// <item><c>Auth:SpaBaseUrl</c> must be an absolute https origin listed in the <c>ClientUrl</c> CORS list;</item>
    /// <item>same-site assertion (amendment A2): <c>ApiUrl</c> and <c>SpaBaseUrl</c> must both be https and their
    /// hosts must each equal <c>Auth:RegistrableDomain</c> or end with <c>"." + RegistrableDomain</c>. A domain
    /// without a dot is refused, except <c>localhost</c> in Development. The public suffix list was rejected on
    /// purpose (new package + stale list; every deploy is per customer with a known domain).</item>
    /// </list>
    /// </para>
    /// Error messages name the key and show at most a scheme/host — never a full URL (which could carry
    /// userinfo) and never a secret.
    /// </summary>
    public sealed class AuthOptions
    {
        public const string SectionName = "Auth";
        public const string AccountApiEnabledKey = "Auth:AccountApi:Enabled";
        public const string UiModeKey = "Auth:UiMode";
        public const string SpaBaseUrlKey = "Auth:SpaBaseUrl";
        public const string SpaLoginPathKey = "Auth:SpaLoginPath";
        public const string LoginChallengeLifetimeMinutesKey = "Auth:LoginChallengeLifetimeMinutes";
        public const string RegistrableDomainKey = "Auth:RegistrableDomain";
        public const string ApiUrlKey = "ApiUrl";
        public const string ClientUrlKey = "ClientUrl";

        public const string DefaultSpaLoginPath = "/account/login";
        public const int DefaultLoginChallengeLifetimeMinutes = 10;

        /// <summary>SPA origin without a trailing slash (e.g. <c>https://acme.example.com</c>).</summary>
        public string SpaBaseUrl { get; init; } = string.Empty;
        public string SpaLoginPath { get; init; } = DefaultSpaLoginPath;
        public int LoginChallengeLifetimeMinutes { get; init; } = DefaultLoginChallengeLifetimeMinutes;
        /// <summary>Lower-cased, null when unset.</summary>
        public string? RegistrableDomain { get; init; }

        /// <summary>Binds the <c>Auth</c> section and validates it (see the type summary).</summary>
        /// <exception cref="InvalidOperationException">A value is malformed, a retired switch asks for the Razor UI, or a requirement is not met.</exception>
        public static AuthOptions Read(IConfiguration configuration, bool isDevelopment)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            RejectRetiredSwitches(configuration);

            var clientOrigins = SplitOrigins(configuration[ClientUrlKey]);

            var options = new AuthOptions
            {
                SpaBaseUrl = (Blank(configuration[SpaBaseUrlKey]) ?? clientOrigins.FirstOrDefault() ?? string.Empty).TrimEnd('/'),
                SpaLoginPath = ReadPath(configuration),
                LoginChallengeLifetimeMinutes = ReadPositiveInt(configuration, LoginChallengeLifetimeMinutesKey, DefaultLoginChallengeLifetimeMinutes),
                RegistrableDomain = Blank(configuration[RegistrableDomainKey])?.ToLowerInvariant(),
            };

            Validate(options, configuration[ApiUrlKey], clientOrigins, isDevelopment);

            return options;
        }

        private static void Validate(AuthOptions options, string? apiUrl, IReadOnlyList<string> clientOrigins, bool isDevelopment)
        {
            var spa = ParseHttpsOrigin(options.SpaBaseUrl, SpaBaseUrlKey,
                $"Set it (or '{ClientUrlKey}', whose first origin is the default) to the SPA origin, e.g. https://example.com.");

            if (!clientOrigins.Any(o => OriginEquals(o, spa)))
                throw Fail(SpaBaseUrlKey, $"origin '{spa.Scheme}://{spa.Authority}' is not in the '{ClientUrlKey}' CORS list. Add it to CLIENT_URL or fix the value.");

            var api = ParseHttpsOrigin(apiUrl, ApiUrlKey, "Set it to the API's public https URL; the same-site check needs it.");

            var domain = options.RegistrableDomain;
            if (domain == null)
                throw Fail(RegistrableDomainKey, "is required (same-site assertion): set it to the domain both the API and the SPA live under, e.g. example.com.");

            if (domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains('/') || domain.Contains(':'))
                throw Fail(RegistrableDomainKey, "must be a bare domain name such as example.com (no scheme, port, path or leading/trailing dot).");

            if (!domain.Contains('.') && !(isDevelopment && domain == "localhost"))
                throw Fail(RegistrableDomainKey, $"'{domain}' has no dot; a registrable domain looks like example.com. Only 'localhost' is accepted, and only in Development.");

            if (!IsUnder(api.Host, domain))
                throw Fail(ApiUrlKey, $"host '{api.Host}' is not '{domain}' or a subdomain of it ('{RegistrableDomainKey}'). The API and the SPA must be same-site for the session cookie model.");

            if (!IsUnder(spa.Host, domain))
                throw Fail(SpaBaseUrlKey, $"host '{spa.Host}' is not '{domain}' or a subdomain of it ('{RegistrableDomainKey}'). The API and the SPA must be same-site for the session cookie model.");
        }

        private static bool IsUnder(string host, string domain)
        {
            host = host.TrimEnd('.').ToLowerInvariant();
            return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        }

        private static Uri ParseHttpsOrigin(string? value, string key, string hint)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw Fail(key, $"is missing. {hint}");

            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                throw Fail(key, $"is not an absolute URL. {hint}");

            if (uri.Scheme != Uri.UriSchemeHttps)
                throw Fail(key, $"must use https (got '{uri.Scheme}'). The API and the SPA must share the https scheme.");

            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw Fail(key, "must not contain user info.");

            return uri;
        }

        private static bool OriginEquals(string candidate, Uri origin)
            => Uri.TryCreate(candidate, UriKind.Absolute, out var c)
               && string.Equals(c.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(c.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
               && c.Port == origin.Port;

        private static void RejectRetiredSwitches(IConfiguration configuration)
        {
            var uiMode = Blank(configuration[UiModeKey]);
            if (uiMode != null && !string.Equals(uiMode, "Spa", StringComparison.OrdinalIgnoreCase))
                throw Fail(UiModeKey, $"must be 'Spa' or unset (got '{uiMode}'): the Razor account pages were removed. See RUNBOOK \"Account UI\".");

            var accountApi = Blank(configuration[AccountApiEnabledKey]);
            if (accountApi != null && !string.Equals(accountApi, "true", StringComparison.OrdinalIgnoreCase))
                throw Fail(AccountApiEnabledKey, $"must be 'true' or unset (got '{accountApi}'): the /account JSON API is always on, it backs the only account UI.");
        }

        private static int ReadPositiveInt(IConfiguration configuration, string key, int fallback)
        {
            var raw = Blank(configuration[key]);
            if (raw == null) return fallback;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0) return value;
            throw Fail(key, $"must be a positive whole number of minutes (got '{raw}').");
        }

        private static string ReadPath(IConfiguration configuration)
        {
            var raw = Blank(configuration[SpaLoginPathKey]);
            if (raw == null) return DefaultSpaLoginPath;
            if (!raw.StartsWith('/') || raw.StartsWith("//") || raw.Contains('?') || raw.Contains('#') || raw.Contains('\\'))
                throw Fail(SpaLoginPathKey, "must be an absolute path starting with a single '/', without query or fragment (e.g. /account/login).");
            return raw.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : DefaultSpaLoginPath;
        }

        private static IReadOnlyList<string> SplitOrigins(string? clientUrl)
            => (clientUrl ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static InvalidOperationException Fail(string key, string message)
            => new($"Configuration value '{key}' {message}");
    }
}
