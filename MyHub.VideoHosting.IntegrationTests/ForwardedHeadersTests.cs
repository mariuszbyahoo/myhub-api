using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-183 through the REAL API Program: its ForwardedHeaders wiring (shared helper, default RFC1918 trust)
    // must ignore a spoofed X-Forwarded-For from an untrusted peer and apply one from a trusted proxy.
    [Collection("app")]
    public class ForwardedHeadersTests
    {
        private readonly AppFixture _app;
        public ForwardedHeadersTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Spoofed_xff_from_an_untrusted_peer_is_ignored()
        {
            var seen = await SendAsync(peer: "203.0.113.9", xff: "198.51.100.77");

            Assert.Equal("203.0.113.9", seen.ip);
            Assert.Equal("http", seen.scheme);
        }

        [Fact]
        public async Task Xff_from_a_trusted_proxy_is_applied()
        {
            var seen = await SendAsync(peer: "172.18.0.5", xff: "198.51.100.77");

            Assert.Equal("198.51.100.77", seen.ip);
            Assert.Equal("https", seen.scheme);
        }

        private async Task<(string ip, string scheme)> SendAsync(string peer, string xff)
        {
            var probeId = Guid.NewGuid().ToString("N");
            await _app.Server.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Scheme = "http";
                c.Request.Path = "/health/live";
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                c.Request.Headers["X-Forwarded-For"] = xff;
                c.Request.Headers["X-Forwarded-Proto"] = "https";
                c.Request.Headers[ForwardedHeadersProbe.Header] = probeId;
            });
            Assert.True(ForwardedHeadersProbe.Seen.TryRemove(probeId, out var seen), "probe did not observe the request");
            return seen;
        }
    }

    /// <summary>
    /// Outermost middleware (registered by <see cref="AppFixture"/>): after the app's whole pipeline has run,
    /// records the client IP and scheme the app ended up with for requests carrying <see cref="Header"/>.
    /// ForwardedHeadersMiddleware does not restore the originals, so this sees what the app saw.
    /// </summary>
    public sealed class ForwardedHeadersProbe : IStartupFilter
    {
        public const string Header = "X-Test-Forwarded-Probe";
        public static readonly ConcurrentDictionary<string, (string ip, string scheme)> Seen = new();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nextMiddleware) =>
            {
                // Recorded when the response starts, not after the pipeline returns: TestServer hands the context
                // back on the first body write, so code after `await nextMiddleware` races the test's read.
                if (ctx.Request.Headers.TryGetValue(Header, out var id))
                {
                    ctx.Response.OnStarting(() =>
                    {
                        var ip = ctx.Connection.RemoteIpAddress;
                        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
                        Seen[id.ToString()] = (ip?.ToString() ?? "", ctx.Request.Scheme);
                        return Task.CompletedTask;
                    });
                }
                await nextMiddleware(ctx);
            });
            next(app);
        };
    }
}
