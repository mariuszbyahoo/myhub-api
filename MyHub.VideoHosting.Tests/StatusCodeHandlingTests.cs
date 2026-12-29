using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Composition;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // RR-API-21: the status-code seam at the real HTTP boundary. Self-hosts exactly what Program.cs calls
    // (AddMyHubStatusCodeHandling + UseMyHubExceptionHandling + UseMyHubStatusCodeHandling) in front of a few
    // test-only endpoints. The real app is covered by IntegrationTests/ErrorResponseTests.
    public class StatusCodeHandlingTests
    {
        private const string Spa = "https://app.example.com";

        private static TestServer Host(string environment = "Production")
        {
            var options = new AuthOptions { SpaBaseUrl = Spa };
            var builder = new WebHostBuilder()
                .UseEnvironment(environment)
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddMyHubStatusCodeHandling();
                })
                .Configure((ctx, app) =>
                {
                    app.UseMyHubExceptionHandling(ctx.HostingEnvironment);
                    app.UseMyHubStatusCodeHandling(options);
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/only-get", () => "ok");
                        e.MapGet("/unauthorized", (HttpContext c) => { c.Response.StatusCode = 401; });
                        e.MapGet("/forbidden", (HttpContext c) => { c.Response.StatusCode = 403; });
                        e.MapGet("/with-body", () => Results.BadRequest(new { code = "own_body" }));
                        e.MapGet("/throws", (HttpContext _) => throw new InvalidOperationException("secret-detail"));
                    });
                });
            return new TestServer(builder);
        }

        private static HttpRequestMessage Browser(HttpMethod method, string path)
        {
            var req = new HttpRequestMessage(method, path);
            req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            return req;
        }

        private static HttpRequestMessage Fetch(HttpMethod method, string path, string accept = "application/json, text/plain, */*")
        {
            var req = new HttpRequestMessage(method, path);
            req.Headers.Accept.ParseAdd(accept);
            return req;
        }

        private static async Task AssertProblem(HttpResponseMessage res, HttpStatusCode expected)
        {
            Assert.Equal(expected, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal((int)expected, json.RootElement.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("title").GetString()));
        }

        [Theory]
        [InlineData("/api/no-such-endpoint", 404)]
        [InlineData("/unauthorized", 401)]
        [InlineData("/forbidden", 403)]
        public async Task Spa_browser_navigation_redirects_to_the_spa_error_route_with_only_the_status(string path, int status)
        {
            using var server = Host();
            using var client = server.CreateClient();

            var res = await client.SendAsync(Browser(HttpMethod.Get, path));

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal($"{Spa}/error?status={status}", res.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task Spa_browser_form_post_with_wrong_method_redirects_too()
        {
            using var server = Host();
            using var client = server.CreateClient();

            var res = await client.SendAsync(Browser(HttpMethod.Post, "/only-get"));

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal($"{Spa}/error?status=405", res.Headers.Location!.OriginalString);
        }

        [Theory]
        [InlineData("GET", "/api/no-such-endpoint", HttpStatusCode.NotFound)]
        [InlineData("GET", "/unauthorized", HttpStatusCode.Unauthorized)]
        [InlineData("GET", "/forbidden", HttpStatusCode.Forbidden)]
        [InlineData("POST", "/only-get", HttpStatusCode.MethodNotAllowed)]
        public async Task Spa_fetch_gets_problem_json_never_an_empty_typeless_body(string method, string path, HttpStatusCode expected)
        {
            using var server = Host();
            using var client = server.CreateClient();

            await AssertProblem(await client.SendAsync(Fetch(new HttpMethod(method), path)), expected);
        }

        [Fact]
        public async Task Spa_fetch_without_an_accept_header_gets_problem_json()
        {
            using var server = Host();
            using var client = server.CreateClient();

            await AssertProblem(await client.GetAsync("/api/no-such-endpoint"), HttpStatusCode.NotFound);
        }

        [Fact]
        public async Task Spa_request_accepting_no_json_still_gets_a_typed_problem_body()
        {
            using var server = Host();
            using var client = server.CreateClient();

            await AssertProblem(await client.SendAsync(Fetch(HttpMethod.Get, "/api/no-such-endpoint", "image/*")), HttpStatusCode.NotFound);
        }

        [Fact]
        public async Task Spa_leaves_a_response_that_already_has_a_body_alone()
        {
            using var server = Host();
            using var client = server.CreateClient();

            var res = await client.SendAsync(Browser(HttpMethod.Get, "/with-body"));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("own_body", await res.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData("text/html")]
        [InlineData("application/json")]
        public async Task Spa_500_is_problem_details_without_exception_detail(string accept)
        {
            using var server = Host();
            using var client = server.CreateClient();

            var res = await client.SendAsync(Fetch(HttpMethod.Get, "/throws", accept));
            var body = await res.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            Assert.Equal(ExceptionHandlingExtensions.GenericTitle, JsonDocument.Parse(body).RootElement.GetProperty("title").GetString());
            Assert.DoesNotContain("secret-detail", body);
            Assert.DoesNotContain("InvalidOperationException", body);
        }
    }
}
