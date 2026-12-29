using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using MyHub.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-183: X-Forwarded-For / X-Forwarded-Proto are honoured only from trusted peers (default RFC1918, i.e. the
    // Traefik container on the Docker network), never from an arbitrary client. Runs the REAL
    // ForwardedHeadersMiddleware with the options the shared helper builds for both the API and the mailbox.
    public class ForwardedHeadersTrustTests
    {
        private const string Internet = "203.0.113.9";   // TEST-NET-3: an untrusted, public peer
        private const string Traefik = "172.18.0.5";     // a Docker default-pool address
        private const string Spoofed = "198.51.100.77";

        [Fact]
        public async Task Spoofed_headers_from_an_untrusted_peer_are_ignored()
        {
            await using var app = await StartApp();
            var (ip, scheme) = await Send(app, Internet, xff: Spoofed, proto: "https");

            Assert.Equal(Internet, ip);
            Assert.Equal("http", scheme);
        }

        [Theory]
        [InlineData("172.18.0.5")]
        [InlineData("10.1.2.3")]
        [InlineData("192.168.50.2")]
        [InlineData("::ffff:172.18.0.5")] // Kestrel's dual-mode socket reports IPv4 peers as IPv4-mapped IPv6
        public async Task Headers_from_a_trusted_proxy_are_applied(string peer)
        {
            await using var app = await StartApp();
            var (ip, scheme) = await Send(app, peer, xff: Spoofed, proto: "https");

            Assert.Equal(Spoofed, ip);
            Assert.Equal("https", scheme);
        }

        [Fact]
        public async Task Only_the_hop_Traefik_appended_is_read()
        {
            // ForwardLimit = 1: a client-forged entry further left in the chain is never promoted.
            await using var app = await StartApp();
            var (ip, _) = await Send(app, Traefik, xff: "6.6.6.6, " + Spoofed, proto: "https");

            Assert.Equal(Spoofed, ip);
        }

        [Fact]
        public async Task Configured_networks_replace_the_default()
        {
            await using var app = await StartApp(new() { [ForwardedHeadersTrust.KnownNetworksKey] = "172.18.0.0/16" });

            Assert.Equal(Spoofed, (await Send(app, Traefik, xff: Spoofed, proto: "https")).ip);
            // 10.x is RFC1918 but no longer trusted once the instance narrows the setting.
            Assert.Equal("10.0.0.5", (await Send(app, "10.0.0.5", xff: Spoofed, proto: "https")).ip);
        }

        [Fact]
        public async Task Configured_proxies_are_trusted()
        {
            await using var app = await StartApp(new()
            {
                [ForwardedHeadersTrust.KnownNetworksKey] = "172.18.0.0/16",
                [ForwardedHeadersTrust.KnownProxiesKey] = "203.0.113.9",
            });

            Assert.Equal(Spoofed, (await Send(app, Internet, xff: Spoofed, proto: "https")).ip);
        }

        [Fact]
        public void Defaults_are_rfc1918_with_forward_limit_1()
        {
            var options = Resolve(new());

            Assert.Equal(1, options.ForwardLimit);
            Assert.Contains(System.Net.IPNetwork.Parse("10.0.0.0/8"), options.KnownIPNetworks);
            Assert.Contains(System.Net.IPNetwork.Parse("172.16.0.0/12"), options.KnownIPNetworks);
            Assert.Contains(System.Net.IPNetwork.Parse("192.168.0.0/16"), options.KnownIPNetworks);
            Assert.Contains(System.Net.IPNetwork.Parse("127.0.0.0/8"), options.KnownIPNetworks);
            Assert.Equal(4, options.KnownIPNetworks.Count);
            Assert.Equal(new[] { IPAddress.IPv6Loopback }, options.KnownProxies);
        }

        [Fact]
        public void A_blank_setting_falls_back_to_the_default()
        {
            // compose passes ${VAR:-} through as an empty string; that must not mean "trust nothing but loopback"
            // silently, nor "trust everyone".
            var options = Resolve(new() { [ForwardedHeadersTrust.KnownNetworksKey] = "  " });

            Assert.Equal(4, options.KnownIPNetworks.Count);
        }

        [Theory]
        [InlineData(ForwardedHeadersTrust.KnownNetworksKey, "172.18.0.5")]
        [InlineData(ForwardedHeadersTrust.KnownNetworksKey, "not-a-cidr")]
        [InlineData(ForwardedHeadersTrust.KnownProxiesKey, "172.18.0.0/16")]
        public void An_invalid_entry_fails_at_startup(string key, string value)
        {
            var config = Config(new() { [key] = value });

            var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddTrustedForwardedHeaders(config));
            Assert.Contains(key, ex.Message);
        }

        // ---- harness ----

        private static IConfiguration Config(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        private static Microsoft.AspNetCore.Builder.ForwardedHeadersOptions Resolve(Dictionary<string, string?> values)
        {
            var services = new ServiceCollection().AddOptions().AddTrustedForwardedHeaders(Config(values));
            return services.BuildServiceProvider()
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>().Value;
        }

        private static async Task<WebApplication> StartApp(Dictionary<string, string?>? values = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddTrustedForwardedHeaders(Config(values ?? new()));
            var app = builder.Build();
            app.UseForwardedHeaders();
            app.Run(ctx => ctx.Response.WriteAsync($"{ctx.Connection.RemoteIpAddress}|{ctx.Request.Scheme}"));
            await app.StartAsync();
            return app;
        }

        private static async Task<(string ip, string scheme)> Send(WebApplication app, string peer, string xff, string proto)
        {
            var ctx = await app.GetTestServer().SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Scheme = "http";
                c.Request.Path = "/";
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                c.Request.Headers["X-Forwarded-For"] = xff;
                c.Request.Headers["X-Forwarded-Proto"] = proto;
            });
            var body = await new System.IO.StreamReader(ctx.Response.Body).ReadToEndAsync();
            var parts = body.Split('|');
            var ip = IPAddress.Parse(parts[0]);
            return ((ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString(), parts[1]);
        }
    }
}
