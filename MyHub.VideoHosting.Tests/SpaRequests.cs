using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>For tests that host a controller themselves: its CSRF check passes, as it does for the real SPA.</summary>
    internal static class SpaRequests
    {
        public const string Origin = "https://spa.test.local";

        public static IServiceCollection AddSpaOrigin(this IServiceCollection services) =>
            services.AddSingleton(new SpaOrigins(new[] { Origin }));

        /// <summary>A client that sends the SPA's Origin and X-CSRF with every request.</summary>
        public static HttpClient CreateSpaClient(this TestServer server)
        {
            var client = server.CreateClient();
            client.DefaultRequestHeaders.Add("Origin", Origin);
            client.DefaultRequestHeaders.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            return client;
        }
    }
}
