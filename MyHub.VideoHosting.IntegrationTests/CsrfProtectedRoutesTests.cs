using System.Net;
using System.Security.Claims;
using System.Text;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// The CSRF layers on every route that carries them, through the real pipeline (/account/*, which shares rate-limit
    /// buckets with its own suites, is AccountApiRouteGroupTests). Which actions must carry them is
    /// CsrfCoverageTests; that each route still succeeds with them is covered by its own tests, whose clients send the
    /// SPA's headers (AppFixture.AsSpa).
    /// </summary>
    [Collection("app")]
    public class CsrfProtectedRoutesTests
    {
        private readonly AppFixture _app;
        public CsrfProtectedRoutesTests(AppFixture app)
        {
            _app = app;
            _sessionCookies = new Lazy<string>(MintSessionCookies);
        }

        // Both session cookies, with every role a protected route asks for: authentication and authorization run before
        // the CSRF check, and the point is that a valid session does not help a forged request.
        private readonly Lazy<string> _sessionCookies;

        private string MintSessionCookies()
        {
            const string userId = "00000000-0000-0000-0000-000000000001";
            var roles = new[] { "admin", "subscriber" };
            var scheme = IdentityConstants.ApplicationScheme;
            var claims = roles.Select(r => new Claim(ClaimTypes.Role, r)).Append(new Claim(ClaimTypes.NameIdentifier, userId));
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, scheme)),
                new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, scheme);
            var options = _app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
            return $"stac={_app.MintTokenWithRoles(userId, null, roles)}; {options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
        }

        private sealed record ProtectedRoute(HttpMethod Method, string Path, bool OriginOnly, string? ContentType);

        private IReadOnlyList<ProtectedRoute> Routes() =>
            (from endpoint in _app.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
             let action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()
             let check = action?.FilterDescriptors.Select(f => f.Filter).OfType<RequireSpaOriginAttribute>().FirstOrDefault()
             where check != null
             from method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>()
             where method is not ("GET" or "HEAD" or "OPTIONS")
             let path = string.Join('/', endpoint.RoutePattern.PathSegments.Select(s => string.Concat(s.Parts.Select(Segment))))
             select new ProtectedRoute(new HttpMethod(method), "/" + path, check.OriginOnly,
                 endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>()?.ContentTypes.FirstOrDefault()))
            .Where(r => !r.Path.StartsWith("/account/")).DistinctBy(r => (r.Method, r.Path)).ToList();

        private static string Segment(Microsoft.AspNetCore.Routing.Patterns.RoutePatternPart part) => part switch
        {
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal => literal.Content,
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternParameterPart => Guid.Empty.ToString(),
            _ => string.Empty,
        };

        private async Task<(HttpStatusCode Status, bool CsrfFailed)> Send(
            HttpClient client, ProtectedRoute route, string? origin, bool csrfHeader, bool signedIn)
        {
            var request = new HttpRequestMessage(route.Method, route.Path);
            if (route.ContentType != null) request.Content = new StringContent("{}", Encoding.UTF8, route.ContentType);
            if (origin != null) request.Headers.Add("Origin", origin);
            if (csrfHeader) request.Headers.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            if (signedIn) request.Headers.Add("Cookie", _sessionCookies.Value);
            using var response = await client.SendAsync(request);
            return (response.StatusCode, (await response.Content.ReadAsStringAsync()).Contains(AccountErrorCodes.CsrfFailed));
        }

        [Fact]
        public void The_routes_named_in_the_csrf_review_are_among_them()
        {
            var routes = Routes().Select(r => $"{r.Method} {r.Path.Replace(Guid.Empty.ToString(), "*")}").ToArray();

            foreach (var expected in new[]
            {
                "POST /Users/*/roles/creator", "POST /Users/SubscriptionCancellation", "POST /Users/OrderCancellation",
                "POST /Processing/upload", "POST /Processing/thumbnail/*", "POST /Processing/duration-backfill",
                "POST /admin/pages/*/publish", "POST /Collections/*/videos/*", "POST /StripeAccounts/onboarding-link",
                "POST /api/comments/reports/*/dismiss", "POST /api/comments/*/report", "POST /api/announcements/*/dismiss",
                "POST /auth/token", "POST /auth/logout",
            })
                Assert.Contains(expected, routes, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_missing_or_foreign_origin_is_403_on_every_route_for_a_signed_in_user()
        {
            using var client = _app.CreateRawClient();
            var wrong = new List<string>();

            foreach (var route in Routes())
                foreach (var origin in new[] { null, "https://evil.test", "https://spa.test.local.evil.test", "null" })
                {
                    var (status, csrfFailed) = await Send(client, route, origin, csrfHeader: true, signedIn: true);
                    if (status != HttpStatusCode.Forbidden || !csrfFailed) wrong.Add($"{route.Method} {route.Path} from {origin ?? "nowhere"}: {(int)status}");
                }

            Assert.Empty(wrong);
        }

        [Fact]
        public async Task A_missing_csrf_header_is_403_on_every_route_but_the_token_endpoint()
        {
            using var client = _app.CreateRawClient();
            var passed = new List<string>();

            foreach (var route in Routes())
                if (!(await Send(client, route, AccountApiCsrf.SpaOrigin, csrfHeader: false, signedIn: true)).CsrfFailed) passed.Add(route.Path);

            Assert.Equal(new[] { "/Auth/token" }, passed);
        }

        // The other half for the routes of the review: with the SPA's headers the same signed-in request reaches the action.
        // The targets do not exist, so the answer is the action's own one for that; each action's success is in its own tests.
        [Theory]
        [InlineData("/Users/{0}/roles/creator", 404)]
        [InlineData("/Users/SubscriptionCancellation", 400)]
        [InlineData("/Users/OrderCancellation", 404)]
        [InlineData("/Processing/upload", 400)]
        [InlineData("/Processing/thumbnail/{0}", 400)]
        [InlineData("/Processing/duration-backfill", 202)]
        [InlineData("/admin/pages/{0}/publish", 404)]
        [InlineData("/Collections/{0}/videos/{0}", 404)]
        [InlineData("/StripeAccounts/onboarding-link", 409)]
        [InlineData("/api/comments/reports/{0}/dismiss", 404)]
        [InlineData("/api/comments/{0}/report", 404)]
        [InlineData("/api/announcements/{0}/dismiss", 404)]
        public async Task With_the_spa_origin_and_header_a_signed_in_request_reaches_the_action(string path, int expected)
        {
            using var client = _app.CreateRawClient();
            var request = new HttpRequestMessage(HttpMethod.Post, string.Format(path, Guid.NewGuid()));
            request.Headers.Add("Origin", AccountApiCsrf.SpaOrigin);
            request.Headers.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            request.Headers.Add("Cookie", _sessionCookies.Value);
            if (path.StartsWith("/Processing/") && !path.EndsWith("backfill")) request.Content = new MultipartFormDataContent { { new StringContent("x"), "title" } };
            else if (path.EndsWith("/report")) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request);

            Assert.True((int)response.StatusCode == expected, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        [Fact]
        public async Task With_the_spa_origin_and_header_a_comment_can_be_reported_and_the_report_dismissed()
        {
            var author = Guid.NewGuid().ToString();
            var reporter = Guid.NewGuid().ToString();
            var comment = new Comment { UserId = author, Content = "reported", CreatedAt = DateTimeOffset.UtcNow };
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var id in new[] { author, reporter })
                    db.Users.Add(new MyHubUser { Id = id, UserName = $"{id}@csrf.test", Email = $"{id}@csrf.test", EmailConfirmed = true });
                var film = new VideoMetadata
                {
                    Id = Guid.NewGuid(), Name = "Commented", Description = "", Length = "1", ThumbnailName = "", BlobUrl = "",
                    CreatedOn = DateTimeOffset.UtcNow,
                };
                db.VideosMetadata.Add(film);
                comment.VideoMetadataId = film.Id;
                db.Comments.Add(comment);
                await db.SaveChangesAsync();
            }

            using var client = _app.CreateRawClient();
            async Task<HttpStatusCode> Post(string path, string token)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                request.Headers.Add("Origin", AccountApiCsrf.SpaOrigin);
                request.Headers.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
                request.Headers.Add("Cookie", $"stac={token}");
                return (await client.SendAsync(request)).StatusCode;
            }

            Assert.Equal(HttpStatusCode.Created, await Post($"/api/comments/{comment.Id}/report", _app.MintTokenWithRoles(reporter, null, "subscriber")));
            Assert.Equal(HttpStatusCode.NoContent, await Post($"/api/comments/reports/{comment.Id}/dismiss", _app.MintAdminToken()));
        }
    }
}
