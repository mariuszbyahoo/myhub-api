using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MyHub.VideoHosting.API;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // Boots the REAL app (own Postgres container, "Testing" env) with Seed:MarketingPages=false — the setting
    // a co-hosted instance with its own brand uses — and proves the boot seeder creates NO marketing page.
    // The default (key absent => pages seeded) stays covered by PagesTests on the shared AppFixture.
    public sealed class MarketingSeedDisabledFixture : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16").Build();
        private WebApplicationFactory<Program> _factory = null!;
        public HttpClient Client { get; private set; } = null!;
        public System.IServiceProvider Services => _factory.Services;

        public async Task InitializeAsync()
        {
            await _pg.StartAsync();
            var conn = _pg.GetConnectionString();
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Testing");
                b.UseSetting("ConnectionStrings:DefaultConnection", conn);
                b.UseSetting("ApiUrl", AppFixture.ApiUrl);
                b.UseSetting("ClientId", AppFixture.ClientId);
                b.UseSetting("JWTSecretKey", AppFixture.JwtSecretKey);
                b.UseSetting("AdminEmail", AppFixture.AdminEmail);
                b.UseSetting("ClientUrl", AppFixture.SpaBase);
                b.UseSetting("Auth:RegistrableDomain", "myhub.local");
                b.UseSetting("PaymentMode", "None");
                b.UseSetting("SMTPHost", "localhost");
                b.UseSetting("SMTPPort", "25");
                b.UseSetting("SMTPUser", "test");
                b.UseSetting("SMTPPassword", "test");
                b.UseSetting("Storage:R2:AccountId", "testacct");
                b.UseSetting("Storage:R2:AccessKeyId", "testkey");
                b.UseSetting("Storage:R2:SecretAccessKey", "testsecret");
                b.UseSetting("Storage:R2:BucketName", "testbucket");
                b.UseSetting("Storage:R2:PublicBaseUrl", "https://media.test.local");
                b.UseSetting("Storage:R2:PlaybackSigningSecret", "testplaybacksecret");
                foreach (var policy in RateLimitingExtensions.Defaults.Keys)
                    b.UseSetting($"{RateLimitingExtensions.SectionName}:{policy}:PermitLimit", "100");
                // The setting under test.
                b.UseSetting("Seed:MarketingPages", "false");
            });
            Client = _factory.CreateClient(); // boots -> MigrateAndPopulateDatabase
        }

        public async Task DisposeAsync()
        {
            Client?.Dispose();
            if (_factory != null) await _factory.DisposeAsync();
            await _pg.DisposeAsync();
        }
    }

    public class MarketingSeedDisabledTests : IClassFixture<MarketingSeedDisabledFixture>
    {
        private readonly MarketingSeedDisabledFixture _app;
        public MarketingSeedDisabledTests(MarketingSeedDisabledFixture app) => _app = app;

        [Fact]
        public void Boot_seeds_no_marketing_pages()
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(db.Pages.Any(p => p.Slug == "showcase"));
            Assert.False(db.Pages.Any(p => p.Slug == "about"));
            Assert.False(db.Pages.Any(p => p.IsHome));
        }

        [Fact]
        public async Task Showcase_and_home_are_404()
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync("/pages/showcase")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _app.Client.GetAsync("/pages")).StatusCode);
        }
    }
}
