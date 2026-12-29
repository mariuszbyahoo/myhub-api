namespace MyHub.VideoHosting.IntegrationTests
{
    [Collection("app")]
    public class SmokeTests
    {
        private readonly AppFixture _app;
        public SmokeTests(AppFixture app) => _app = app;

        [Fact]
        public async Task App_boots_and_serves_an_anonymous_endpoint()
        {
            // HasAnyProduct is [AllowAnonymous] and touches the DB — proves the app booted, Postgres is
            // reachable (Testcontainers), and the request pipeline is wired, all with no live infra.
            var res = await _app.Client.GetAsync("/StripeProducts/HasAnyProduct");
            Assert.True(res.IsSuccessStatusCode, $"status {(int)res.StatusCode}");
        }
    }
}
