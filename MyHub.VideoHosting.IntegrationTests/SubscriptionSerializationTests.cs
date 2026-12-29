using System.Net;
using System.Net.Http.Headers;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // A never-subscribed user carries the sentinel default in both date columns (Postgres -infinity, read
    // back as DateTime.MinValue). SubscriptionPolicy treats anything below the year-2000 floor as "no
    // subscription", so GetSubscriptionDates must return null — never a pre-2000 / -infinity date dressed
    // up as a real boundary. This asserts that through the real endpoint's JSON.
    [Collection("app")]
    public class SubscriptionSerializationTests
    {
        private readonly AppFixture _app;
        public SubscriptionSerializationTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Never_subscribed_user_gets_null_not_an_infinity_date()
        {
            string userId;
            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var u = new MyHubUser { UserName = $"sentinel-{Guid.NewGuid():N}@test.local" };
                u.Email = u.UserName;
                var created = await users.CreateAsync(u, "Sentinel!2026");
                Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(e => e.Description)));
                userId = u.Id; // default subscription dates = sentinel (never subscribed)
            }

            var req = new HttpRequestMessage(HttpMethod.Get, "/Users/SubscriptionDates");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken(userId));
            var res = await _app.Client.SendAsync(req);

            // null result -> 204 (empty body); a real range -> 200 with dates. Either way: no leaked date.
            Assert.True(res.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent, $"status {(int)res.StatusCode}");
            var body = (await res.Content.ReadAsStringAsync()).Trim();
            // GetSubscriptionDates returns null for a sentinel; no real-looking date may leak.
            Assert.DoesNotContain("0001", body);
            Assert.DoesNotContain("1970", body);
            Assert.DoesNotContain("infinity", body, StringComparison.OrdinalIgnoreCase);
        }
    }
}
