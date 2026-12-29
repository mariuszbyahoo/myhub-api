using Microsoft.Extensions.Configuration;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// RR-API-11 (design §2.3): the SPA origin allowlist, read once from <c>ClientUrl</c> (comma/semicolon list).
    /// One source for the CORS policies and the <see cref="RequireSpaOriginAttribute"/> CSRF origin check, so the
    /// two can never disagree about which origin is "the SPA".
    /// <para>
    /// Origins are normalized to <c>scheme://host[:port]</c> (lower case, no trailing slash, default port dropped):
    /// that is the exact form a browser sends in the <c>Origin</c> header. Matching is exact on that form, so a
    /// sibling subdomain (<c>https://evil.example.com</c>) never matches <c>https://example.com</c>.
    /// </para>
    /// </summary>
    public sealed class SpaOrigins
    {
        /// <summary>The CRA dev server origin the Development CORS policy has always allowed.</summary>
        public const string DevelopmentOrigin = "https://localhost:44495";

        private readonly HashSet<string> _allowed;

        /// <summary>Normalized <c>ClientUrl</c> origins (the Production CORS allowlist).</summary>
        public IReadOnlyList<string> ClientOrigins { get; }

        /// <summary>Every origin the CSRF check accepts (Development adds <see cref="DevelopmentOrigin"/>).</summary>
        public IReadOnlyCollection<string> AllowedOrigins => _allowed;

        public SpaOrigins(IEnumerable<string> clientOrigins, bool includeDevelopmentOrigin = false)
        {
            ClientOrigins = clientOrigins.Select(Normalize).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            _allowed = new HashSet<string>(ClientOrigins, StringComparer.OrdinalIgnoreCase);
            if (includeDevelopmentOrigin) _allowed.Add(DevelopmentOrigin);
        }

        /// <summary>
        /// Reads <c>ClientUrl</c>. In Production it must be non-empty and every entry must be https, otherwise
        /// startup fails naming the key (credentialed CORS + the CSRF origin check rely on it).
        /// </summary>
        /// <exception cref="InvalidOperationException">Production with an empty or non-https <c>ClientUrl</c>.</exception>
        public static SpaOrigins Read(IConfiguration configuration, bool isDevelopment, bool isProduction)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));
            var raw = Split(configuration[AuthOptions.ClientUrlKey]);
            if (isProduction) ValidateForProduction(raw);
            return new SpaOrigins(raw, includeDevelopmentOrigin: isDevelopment);
        }

        public static void ValidateForProduction(IReadOnlyList<string> clientUrls)
        {
            if (clientUrls.Count == 0)
                throw new InvalidOperationException(
                    $"Configuration value '{AuthOptions.ClientUrlKey}' is empty. Production requires the SPA origin list (CLIENT_URL), e.g. https://example.com.");

            foreach (var entry in clientUrls)
            {
                if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                    throw new InvalidOperationException(
                        $"Configuration value '{AuthOptions.ClientUrlKey}' contains an entry that is not an absolute URL. Every entry must look like https://example.com.");
                if (uri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException(
                        $"Configuration value '{AuthOptions.ClientUrlKey}' contains a '{uri.Scheme}' origin ('{uri.Host}'). Production requires every entry to be https.");
            }
        }

        /// <summary>True only for a non-empty <c>Origin</c> that exactly matches an allowed origin.</summary>
        public bool IsAllowed(string? origin)
            => !string.IsNullOrWhiteSpace(origin) && _allowed.Contains(origin.Trim());

        public static IReadOnlyList<string> Split(string? clientUrl)
            => (clientUrl ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static string Normalize(string value)
        {
            var trimmed = value.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                return trimmed.ToLowerInvariant();
            var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port;
            return $"{uri.Scheme}://{uri.Host}{port}".ToLowerInvariant();
        }
    }
}
