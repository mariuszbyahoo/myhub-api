using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.Hosting
{
    /// <summary>
    /// KAN-183: which peers may set X-Forwarded-For / X-Forwarded-Proto. Shared by the API and the mailbox.
    /// <para>
    /// Before this, both apps cleared KnownNetworks/KnownProxies, i.e. trusted EVERY peer, so any client could
    /// spoof its IP (breaking per-IP rate limiting and the anonymous view-key hash) and its scheme.
    /// </para>
    /// <para>
    /// Now only peers inside <see cref="KnownNetworksKey"/> (default: the RFC1918 private ranges, which contain
    /// every Docker default address pool, so the Traefik container on the compose network is trusted on any
    /// VPS without a deploy change) or listed in <see cref="KnownProxiesKey"/> are trusted, plus loopback.
    /// The api/mailbox containers publish no ports, so internet traffic only reaches them through Traefik,
    /// which overwrites a client-supplied X-Forwarded-For with the socket peer.
    /// </para>
    /// <para>
    /// <see cref="ForwardedHeadersOptions.ForwardLimit"/> is 1: only the single hop Traefik appends is read.
    /// Cloudflare (orange-cloud hosts) is NOT handled here: CF-Connecting-IP is deliberately ignored, and behind
    /// Cloudflare the client IP the app sees is the Cloudflare edge address until Traefik's entrypoint trusts
    /// Cloudflare's ranges (see deploy/RUNBOOK.md, "Forwarded headers").
    /// </para>
    /// </summary>
    public static class ForwardedHeadersTrust
    {
        /// <summary>Comma-separated CIDRs. Env: <c>ForwardedHeaders__KnownNetworks</c>. Blank/unset = <see cref="DefaultKnownNetworks"/>.</summary>
        public const string KnownNetworksKey = "ForwardedHeaders:KnownNetworks";

        /// <summary>Comma-separated single IPs. Env: <c>ForwardedHeaders__KnownProxies</c>. Blank/unset = none.</summary>
        public const string KnownProxiesKey = "ForwardedHeaders:KnownProxies";

        /// <summary>RFC1918. IPv6 ULA (fc00::/7) is left out: Docker IPv6 is not enabled in the compose files.</summary>
        public const string DefaultKnownNetworks = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16";

        /// <summary>Registers <see cref="ForwardedHeadersOptions"/>; the app still calls <c>UseForwardedHeaders()</c>.</summary>
        public static IServiceCollection AddTrustedForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
        {
            // Parse now, not on first request: a typo in the config should stop the container at startup.
            var networks = ParseNetworks(configuration[KnownNetworksKey]);
            var proxies = ParseProxies(configuration[KnownProxiesKey]);
            services.Configure<ForwardedHeadersOptions>(options => Apply(options, networks, proxies));
            return services;
        }

        public static void Apply(ForwardedHeadersOptions options, IReadOnlyList<System.Net.IPNetwork> networks, IReadOnlyList<IPAddress> proxies)
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;

            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            // Loopback stays trusted (same container only, e.g. an in-container health probe).
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("127.0.0.0/8"));
            options.KnownProxies.Add(IPAddress.IPv6Loopback);

            foreach (var network in networks) options.KnownIPNetworks.Add(network);
            foreach (var proxy in proxies) options.KnownProxies.Add(proxy);
        }

        public static IReadOnlyList<System.Net.IPNetwork> ParseNetworks(string? value)
        {
            var raw = string.IsNullOrWhiteSpace(value) ? DefaultKnownNetworks : value;
            return Split(raw)
                .Select(entry => System.Net.IPNetwork.TryParse(entry, out var network)
                    ? network
                    : throw new InvalidOperationException($"'{KnownNetworksKey}' contains '{entry}', which is not a CIDR network (e.g. 172.18.0.0/16)."))
                .ToList();
        }

        public static IReadOnlyList<IPAddress> ParseProxies(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Array.Empty<IPAddress>();
            return Split(value)
                .Select(entry => IPAddress.TryParse(entry, out var address)
                    ? address
                    : throw new InvalidOperationException($"'{KnownProxiesKey}' contains '{entry}', which is not an IP address."))
                .ToList();
        }

        private static IEnumerable<string> Split(string value) =>
            value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
