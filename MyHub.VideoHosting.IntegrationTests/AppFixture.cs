using System.Linq;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using MyHub.VideoHosting.API;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;

namespace MyHub.VideoHosting.IntegrationTests
{
    // One ephemeral Postgres (real schema incl. the partial unique index — SQLite/InMemory can't model it)
    // + one booted app, shared across the whole integration suite. Boots the REAL Program under the
    // "Testing" environment, so the composition seam (in-memory bus, no Hangfire server, PaymentMode=None)
    // is what's exercised — no RabbitMQ, no Hangfire worker, no Stripe, no live infra.
    public sealed class AppFixture : IAsyncLifetime
    {
        public const string ApiUrl = "https://test.myhub.local";
        /// <summary>Where every account link and redirect points (Auth:SpaBaseUrl).</summary>
        public const string SpaBase = "https://spa.myhub.local";
        public const string ClientId = "11111111-1111-1111-1111-111111111111";
        public const string JwtSecretKey = "integration-test-signing-key-please-32b+long-enough-for-hs256";
        public const string AdminEmail = "seed-admin@test.local";

        private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16")
            .Build();

        private WebApplicationFactory<Program> _factory = null!;
        public HttpClient Client { get; private set; } = null!;
        public IServiceProvider Services => _factory.Services;
        // Raw TestServer access, for tests that must set connection-level state (e.g. RemoteIpAddress).
        public TestServer Server => _factory.Server;
        // The controllable Stripe stand-in (shared singleton; the "app" collection runs serially).
        public FakeStripeProductsService Stripe { get; } = new();

        public async Task InitializeAsync()
        {
            await _pg.StartAsync();
            var conn = _pg.GetConnectionString();

            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Testing");
                // Host settings (UseSetting) land in builder.Configuration reliably and early — before
                // Program reads ApiUrl/ClientId/JWTSecretKey/AdminEmail during startup.
                b.UseSetting("ConnectionStrings:DefaultConnection", conn);
                b.UseSetting("ApiUrl", ApiUrl);
                b.UseSetting("AllowedHosts", "test.myhub.local;localhost");
                b.UseSetting("ClientId", ClientId);
                b.UseSetting("JWTSecretKey", JwtSecretKey);
                b.UseSetting("AdminEmail", AdminEmail);
                // Two origins: the CSRF/CORS origin most tests send, and the SPA base, which must be same-site with ApiUrl.
                b.UseSetting("ClientUrl", "https://spa.test.local," + SpaBase);
                b.UseSetting("Auth:SpaBaseUrl", SpaBase);
                b.UseSetting("Auth:RegistrableDomain", "myhub.local");
                // Payments ENABLED (so the content-checkout path is reachable) but every Stripe call goes
                // through the controllable FakeStripeProductsService below — no live account is ever hit.
                b.UseSetting("PaymentMode", "Standalone");
                b.UseSetting("StripeTestAPIKey", "sk_test_dummy");
                b.UseSetting("StripeTestWebhookSigningKey", "whsec_dummy");
                b.UseSetting("SMTPHost", "localhost");
                b.UseSetting("SMTPPort", "25");
                b.UseSetting("SMTPUser", "test");
                b.UseSetting("SMTPPassword", "test");
                // Dummy-but-valid R2 config so the S3 client constructs (a boot-time hosted service resolves
                // the storage provider). No dial-out happens until a key is actually read/written.
                b.UseSetting("Storage:R2:AccountId", "testacct");
                b.UseSetting("Storage:R2:AccessKeyId", "testkey");
                b.UseSetting("Storage:R2:SecretAccessKey", "testsecret");
                b.UseSetting("Storage:R2:BucketName", "testbucket");
                b.UseSetting("Storage:R2:PublicBaseUrl", "https://media.test.local");
                b.UseSetting("Storage:R2:PlaybackSigningSecret", "testplaybacksecret");
                // KAN-182: every HttpClient request here has no RemoteIpAddress, so the whole suite shares ONE
                // rate-limit bucket per policy. Raise the limits well above what the suite sends; RateLimitingTests
                // reads these effective limits and uses its own per-test client IPs.
                foreach (var policy in RateLimitingExtensions.Defaults.Keys)
                    b.UseSetting($"{RateLimitingExtensions.SectionName}:{policy}:PermitLimit", "100");
                // DeoVR deliberately sets NO DeoVR:* keys — so the tests exercise the SAME fallback prod
                // uses: launch-token secret <- Storage:R2:PlaybackSigningSecret, descriptor base <- ApiUrl.

                // Swap the real Stripe products service for the controllable fake (singleton so tests can
                // flip PriceIsActive). Other Stripe surfaces stay real but are never dialed by these tests.
                b.ConfigureTestServices(services =>
                {
                    // RR-API-11: the test-only /account probe controller (AccountApiProbeController).
                    services.AddControllers().AddApplicationPart(typeof(AppFixture).Assembly);
                    services.RemoveAll<IStripeProductsService>();
                    services.AddSingleton<IStripeProductsService>(Stripe);
                    // Passive: only records requests that carry its header (see ForwardedHeadersTests).
                    services.AddSingleton<IStartupFilter, ForwardedHeadersProbe>();
                    // NB: keep the REAL IBackgroundJobClient — resolving it is what initializes
                    // JobStorage.Current, which the IMonitoringApi singleton (used by UsersService) needs.
                });
            });
            // First client build boots the app -> runs MigrateAndPopulateDatabase against the container.
            Client = AsSpa(_factory.CreateClient());
        }

        /// <summary>
        /// Makes the client send what the SPA sends with every call: an allowed Origin and X-CSRF. A request that sets
        /// either header itself keeps its own value.
        /// </summary>
        private static HttpClient AsSpa(HttpClient client)
        {
            client.DefaultRequestHeaders.Add("Origin", AccountApiCsrf.SpaOrigin);
            client.DefaultRequestHeaders.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            return client;
        }

        /// <summary>A client that adds no headers of its own (no cookie jar, no redirects), for the CSRF rejections.</summary>
        public HttpClient CreateRawClient() => _factory.Server.CreateClient();

        // RR-API-11: the same app with its mail and logs captured, for the /account API tests. Booted
        // lazily, once, against the SAME Postgres (a second database would repoint the process-wide Hangfire
        // JobStorage.Current away from the one the "app" collection asserts against).
        private WebApplicationFactory<Program>? _accountApiFactory;

        public HttpClient CreateAccountApiClient(Uri? baseAddress = null)
        {
            var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
            // KAN-235: pass an https base address when the test must replay the Secure Identity cookies from the jar.
            if (baseAddress != null) options.BaseAddress = baseAddress;
            return AccountApiFactory.CreateClient(options);
        }

        /// <summary>KAN-235: every mail the account API app sent (IEmailService is replaced there; nothing leaves the process).</summary>
        public RecordingEmailService AccountApiEmails { get; } = new();

        /// <summary>KAN-235: every log entry the account API app wrote (for EventId assertions).</summary>
        public CapturingLoggerProvider AccountApiLogs { get; } = new();

        /// <summary>KAN-233: the account API app's TestServer, for requests that need an explicit RemoteIpAddress.</summary>
        public TestServer AccountApiServer => AccountApiFactory.Server;

        /// <summary>KAN-233: the account API app's services (its own singletons, e.g. rate limiters and settings).</summary>
        public IServiceProvider AccountApiServices => AccountApiFactory.Services;

        private WebApplicationFactory<Program> AccountApiFactory
            => _accountApiFactory ??= _factory.WithWebHostBuilder(b =>
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IEmailService>();
                    services.AddSingleton<IEmailService>(AccountApiEmails);
                    TeeLoggerFactory.Install(services, AccountApiLogs);
                });
            });

        // KAN-237: the account API app with the /account mail seam (IAccountEmailDispatcher) recorded in process.
        // Derived from the account API factory, so the parent factory disposes it.
        private WebApplicationFactory<Program>? _passwordResetFactory;

        /// <summary>KAN-237: what the password-reset app mailed.</summary>
        public PasswordResetMailRecorder PasswordResetMail { get; } = new();

        public HttpClient CreatePasswordResetApiClient()
            => PasswordResetFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        public IServiceProvider PasswordResetApiServices => PasswordResetFactory.Services;

        private WebApplicationFactory<Program> PasswordResetFactory
            => _passwordResetFactory ??= AccountApiFactory.WithWebHostBuilder(b =>
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>();
                    services.AddSingleton<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>(PasswordResetMail);
                });
            });

        // KAN-239: the account API app for /account/manage/* with the /account mail seam recorded inline, and the login
        // limits raised further (every manage test signs in first through one shared per-IP AccountLogin bucket).
        // AccountManage is put back to its production default (10) so its 429 is tested as shipped. Derived from the
        // account API factory, so the parent factory disposes it.
        private WebApplicationFactory<Program>? _manageFactory;

        /// <summary>KAN-239: what the manage app mailed.</summary>
        public RegistrationMailRecorder ManageMail { get; } = new();

        /// <summary>KAN-239: a client WITHOUT a cookie jar (the tests carry the cookies themselves), on the https ApiUrl.</summary>
        public HttpClient CreateManageApiClient()
        {
            var client = ManageFactory.Server.CreateClient();
            client.BaseAddress = new Uri(ApiUrl);
            return client;
        }

        public IServiceProvider ManageApiServices => ManageFactory.Services;

        private WebApplicationFactory<Program> ManageFactory
            => _manageFactory ??= AccountApiFactory.WithWebHostBuilder(b =>
            {
                b.UseSetting("RateLimiting:AccountLogin:PermitLimit", "100000");
                b.UseSetting("RateLimiting:AccountLoginPerEmail:PermitLimit", "100000");
                b.UseSetting($"{RateLimitingExtensions.SectionName}:{RateLimitingExtensions.AccountManage}:PermitLimit",
                    RateLimitingExtensions.Defaults[RateLimitingExtensions.AccountManage].PermitLimit.ToString());
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>();
                    services.AddSingleton<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>(ManageMail);
                });
            });

        public async Task DisposeAsync()
        {
            Client?.Dispose();
            if (_accountApiFactory != null) await _accountApiFactory.DisposeAsync();
            if (_factory != null) await _factory.DisposeAsync();
            await _pg.DisposeAsync();
        }

        // A fresh DI scope for seeding/asserting directly against the real DbContext.
        public IServiceScope NewScope() => Services.CreateScope();

        // A dedicated client whose redirect-following is controllable — the OAuth /auth/authorize + /auth/token
        // flows emit 302s (to the SPA login / back to the SPA redirect_uri with an error) that the default
        // auto-following client would chase off-host. Each call returns a fresh client (own cookie jar).
        // Pass an https baseAddress when the test must replay Secure cookies (stac/ltrt/Identity) from the jar.
        public HttpClient CreateClient(bool allowAutoRedirect, Uri? baseAddress = null)
        {
            var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = allowAutoRedirect };
            if (baseAddress != null) options.BaseAddress = baseAddress;
            return AsSpa(_factory.CreateClient(options));
        }

        // Mint a valid stac the real JwtBearer will accept (issuer/audience/signature match the seam config),
        // so admin-gated endpoints are hit exactly as production auth would gate them.
        public string MintAdminToken(string userId = "00000000-0000-0000-0000-000000000001", string? email = null)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecretKey));
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId.ToUpperInvariant()),
                new(ClaimTypes.Role, "admin"),
            };
            if (!string.IsNullOrWhiteSpace(email)) claims.Add(new Claim(ClaimTypes.Email, email));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(1),
                Issuer = ApiUrl,
                Audience = ClientId.ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature),
            };
            var handler = new JwtSecurityTokenHandler();
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        // Mint a stac carrying a single role claim (+ optional email), for tests that need a specific
        // caller role (e.g. a non-admin). Same issuer/audience/signature as MintAdminToken, so the real
        // JwtBearer scheme and the Hangfire filter validate it identically.
        public string MintToken(string role, string? email = null, string userId = "00000000-0000-0000-0000-000000000001")
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecretKey));
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId.ToUpperInvariant()),
                new(ClaimTypes.Role, role),
            };
            if (!string.IsNullOrWhiteSpace(email)) claims.Add(new Claim(ClaimTypes.Email, email));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(1),
                Issuer = ApiUrl,
                Audience = ClientId.ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature),
            };
            var handler = new JwtSecurityTokenHandler();
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        // Mint a stac carrying SEVERAL role claims (one per role, as JwtGenerator now emits them), e.g.
        // ("nonsubscriber", "creator") for a creator. Same issuer/audience/signature as MintToken.
        public string MintTokenWithRoles(string userId, string? email, params string[] roles)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecretKey));
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToUpperInvariant()) };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            if (!string.IsNullOrWhiteSpace(email)) claims.Add(new Claim(ClaimTypes.Email, email));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(1),
                Issuer = ApiUrl,
                Audience = ClientId.ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature),
            };
            var handler = new JwtSecurityTokenHandler();
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        // KAN-236: the account API app with the registration mail seam (IAccountEmailDispatcher) and the Stripe customer
        // service recorded in process. Derived from the account API factory, so the parent factory disposes it.
        private WebApplicationFactory<Program>? _registrationFactory;

        /// <summary>KAN-236: what the registration app mailed and which Stripe customers it created.</summary>
        public RegistrationRecorders Registration { get; } = new();

        public HttpClient CreateRegistrationApiClient()
            => RegistrationFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        public IServiceProvider RegistrationApiServices => RegistrationFactory.Services;

        private WebApplicationFactory<Program> RegistrationFactory
            => _registrationFactory ??= AccountApiFactory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.RemoveAll<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>();
                services.AddSingleton<MyHub.VideoHosting.API.Auth.AccountApi.IAccountEmailDispatcher>(Registration.Mail);
                services.RemoveAll<IStripeCustomerService>();
                services.AddSingleton<IStripeCustomerService>(Registration.Stripe);
            }));
    }

    [CollectionDefinition("app")]
    public sealed class AppCollection : ICollectionFixture<AppFixture> { }
}
