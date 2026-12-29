using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-238 (RR-API-14, design razor-removal §2.4 / §2.10 "login_challenge") through the real pipeline: the real
    /// app (ApiUrl https://test.myhub.local, SpaBaseUrl https://spa.myhub.local), real Identity + Postgres.
    /// </summary>
    [Collection("app")]
    public class LoginChallengeTests
    {
        private const string Password = "Challenge!Test-2026";
        private const string IdentityCookie = ".AspNetCore.Identity.Application";
        private static readonly Guid ClientGuid = Guid.Parse(AppFixture.ClientId);
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";
        private const string Verifier = "login-challenge-verifier-material-0123456789-abcdefghijklmnop";
        private const string SpaLogin = AppFixture.SpaBase + "/account/login";

        private readonly AppFixture _app;
        public LoginChallengeTests(AppFixture app) => _app = app;

        // ------------------------------------------------------------------ issuance

        [Fact]
        public async Task Unauthenticated_authorize_redirects_to_the_spa_login_with_a_challenge()
        {
            await EnsureClientSeededAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            var challenge = await AuthorizeForChallengeAsync(client, "xyz");

            Assert.False(string.IsNullOrEmpty(challenge));
            // base64url: no characters that would need escaping in a query value.
            Assert.Matches("^[A-Za-z0-9_-]+$", challenge);
        }

        // ------------------------------------------------------------------ full chain

        [Fact]
        public async Task Full_chain_authorize_spa_login_next_authorize_code_token()
        {
            await EnsureClientSeededAsync();
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            // 1. authorize (anonymous) -> 302 SPA login with a challenge.
            var challenge = await AuthorizeForChallengeAsync(client, "e2e-state");

            // 2. SPA posts the credentials with the challenge -> signed_in + next on the API origin.
            var login = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false, loginChallenge = challenge });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("signed_in", body.GetProperty("status").GetString());
            var next = new Uri(body.GetProperty("next").GetString()!);
            AssertNextIsTheApiAuthorizeEndpoint(next);

            // 3. next (with the Identity cookie) -> redirect_uri with a code and the original state.
            var (code, state) = await FollowNextAsync(client, next);
            Assert.Equal("e2e-state", state);

            // 4. code + PKCE -> tokens, stac cookie.
            var token = await client.PostAsync("/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = AppFixture.ClientId,
                ["code_verifier"] = Verifier,
            }));
            Assert.Equal(HttpStatusCode.OK, token.StatusCode);
            Assert.False(string.IsNullOrEmpty(JsonDocument.Parse(await token.Content.ReadAsStringAsync())
                .RootElement.GetProperty("access_token").GetString()));
            Assert.Contains(token.Headers.GetValues("Set-Cookie"), c => c.StartsWith("stac="));
        }

        [Fact]
        public async Task Two_factor_and_recovery_steps_return_next_for_a_valid_challenge()
        {
            await EnsureClientSeededAsync();
            var (email, key, recoveryCodes) = await CreateTwoFactorUserAsync();

            using (var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl)))
            {
                var challenge = await AuthorizeForChallengeAsync(client, "2fa-state");
                var first = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false, loginChallenge = challenge });
                Assert.Equal("{\"status\":\"two_factor_required\"}", await first.Content.ReadAsStringAsync());

                var second = await PostAsync(client, "/account/login/2fa",
                    new { code = Totp.Compute(key), rememberMe = false, rememberBrowser = false, loginChallenge = challenge });
                Assert.Equal(HttpStatusCode.OK, second.StatusCode);
                var next = new Uri(JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement.GetProperty("next").GetString()!);
                AssertNextIsTheApiAuthorizeEndpoint(next);
                Assert.Equal("2fa-state", (await FollowNextAsync(client, next)).State);
            }

            using (var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl)))
            {
                var challenge = await AuthorizeForChallengeAsync(client, "recovery-state");
                await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false, loginChallenge = challenge });

                var recovery = await PostAsync(client, "/account/login/recovery", new { recoveryCode = recoveryCodes[0], loginChallenge = challenge });
                Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
                var next = new Uri(JsonDocument.Parse(await recovery.Content.ReadAsStringAsync()).RootElement.GetProperty("next").GetString()!);
                AssertNextIsTheApiAuthorizeEndpoint(next);
            }
        }

        // ------------------------------------------------------------------ F5: parameter injection

        [Fact]
        public async Task State_containing_redirect_uri_survives_as_one_value()
        {
            await EnsureClientSeededAsync();
            const string injected = "abc&redirect_uri=https://evil.example&x=1";
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            var challenge = await AuthorizeForChallengeAsync(client, injected);
            var login = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false, loginChallenge = challenge });
            var next = new Uri(JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("next").GetString()!);

            AssertNextIsTheApiAuthorizeEndpoint(next);
            var query = QueryHelpers.ParseQuery(next.Query);
            Assert.Equal(injected, query["state"].Single());
            Assert.Equal(RedirectUri, query["redirect_uri"].Single());
            Assert.False(query.ContainsKey("x"));

            var (_, state) = await FollowNextAsync(client, next);
            Assert.Equal(injected, state);
        }

        // ------------------------------------------------------------------ invalid challenges

        [Fact]
        public async Task Tampered_challenge_is_400_and_does_not_sign_in()
        {
            await EnsureClientSeededAsync();
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));
            var challenge = await AuthorizeForChallengeAsync(client, "tamper");

            var bytes = WebEncoders.Base64UrlDecode(challenge);
            bytes[bytes.Length / 2] ^= 0x01;
            await AssertInvalidChallengeAsync(client, email, WebEncoders.Base64UrlEncode(bytes));
            await AssertInvalidChallengeAsync(client, email, "not-a-challenge");
        }

        [Fact]
        public async Task Expired_challenge_is_400()
        {
            await EnsureClientSeededAsync();
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            // A genuine challenge (right purpose, right key ring) whose lifetime is over.
            var protector = _app.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(LoginChallengeService.Purpose).ToTimeLimitedDataProtector();
            var expired = WebEncoders.Base64UrlEncode(protector.Protect(PayloadBytes("expired"), DateTimeOffset.UtcNow.AddMinutes(-1)));

            await AssertInvalidChallengeAsync(client, email, expired);
        }

        [Fact]
        public async Task Challenge_protected_under_another_purpose_is_400()
        {
            await EnsureClientSeededAsync();
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));

            var other = _app.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("MyHub.Auth.SomethingElse.v1").ToTimeLimitedDataProtector();
            var foreign = WebEncoders.Base64UrlEncode(other.Protect(PayloadBytes("foreign"), DateTimeOffset.UtcNow.AddMinutes(5)));

            await AssertInvalidChallengeAsync(client, email, foreign);
        }

        [Fact]
        public async Task Redirect_uri_deregistered_after_issuance_is_rejected_on_revalidation()
        {
            var clientGuid = Guid.NewGuid();
            var redirectUri = $"https://spa.test.local/landing-{clientGuid:N}";
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = clientGuid, ClientSecret = "dereg-secret", RedirectUri = redirectUri,
                    AllowedScopes = new List<AllowedScope> { new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = clientGuid } },
                });
                await db.SaveChangesAsync();
            }
            var email = await CreateUserAsync();
            using var client = _app.CreateClient(allowAutoRedirect: false, baseAddress: new Uri(AppFixture.ApiUrl));
            var challenge = await AuthorizeForChallengeAsync(client, "dereg", clientGuid.ToString(), redirectUri);

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var row = await db.OAuthClients.SingleAsync(c => c.Id == clientGuid);
                row.RedirectUri = $"https://spa.test.local/moved-{clientGuid:N}";
                await db.SaveChangesAsync();
            }

            await AssertInvalidChallengeAsync(client, email, challenge);
        }

        // ------------------------------------------------------------------ helpers

        private async Task AssertInvalidChallengeAsync(HttpClient client, string email, string challenge)
        {
            var res = await PostAsync(client, "/account/login", new { email, password = Password, rememberMe = false, loginChallenge = challenge });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(AccountErrorCodes.LoginChallengeInvalid,
                JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            Assert.False(res.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(IdentityCookie + "=")),
                "an invalid challenge must not leave a session behind");
        }

        private static void AssertNextIsTheApiAuthorizeEndpoint(Uri next)
        {
            var api = new Uri(AppFixture.ApiUrl);
            Assert.Equal(api.Scheme, next.Scheme);
            Assert.Equal(api.Host, next.Host);
            Assert.Equal(api.Port, next.Port);
            Assert.Equal("/auth/authorize", next.AbsolutePath);
        }

        private static string AuthorizeUrl(string state, string clientId = AppFixture.ClientId, string redirectUri = RedirectUri)
            => $"/auth/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
               $"&response_type=code&state={Uri.EscapeDataString(state)}&code_challenge={OAuthPkce.S256(Verifier)}&code_challenge_method=S256";

        private static async Task<string> AuthorizeForChallengeAsync(HttpClient client, string state,
            string clientId = AppFixture.ClientId, string redirectUri = RedirectUri)
        {
            var res = await client.GetAsync(AuthorizeUrl(state, clientId, redirectUri));
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!;
            Assert.True(location.IsAbsoluteUri, $"expected an absolute SPA URL, got '{location}'");
            Assert.Equal(SpaLogin, location.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.Equal(new[] { "login_challenge" }, query.Keys.ToArray());
            return query["login_challenge"].Single()!;
        }

        private static async Task<(string Code, string? State)> FollowNextAsync(HttpClient client, Uri next)
        {
            var authorize = await client.GetAsync(next);
            Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
            var landing = authorize.Headers.Location!;
            Assert.StartsWith(RedirectUri, landing.ToString());
            var query = HttpUtility.ParseQueryString(landing.Query);
            Assert.False(string.IsNullOrEmpty(query["code"]));
            return (query["code"]!, query["state"]);
        }

        private static byte[] PayloadBytes(string state) => JsonSerializer.SerializeToUtf8Bytes(
            new LoginChallengePayload(AppFixture.ClientId, RedirectUri, "code", state, OAuthPkce.S256(Verifier), "S256"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        private async Task EnsureClientSeededAsync()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.OAuthClients.AnyAsync(c => c.Id == ClientGuid))
            {
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = ClientGuid, ClientSecret = "integration-secret", RedirectUri = RedirectUri,
                    AllowedScopes = new List<AllowedScope> { new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientGuid } },
                });
                await db.SaveChangesAsync();
            }
        }

        private async Task<string> CreateUserAsync()
        {
            var email = $"challenge-{Guid.NewGuid():N}@test.local";
            using var scope = _app.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            Assert.True((await users.CreateAsync(new MyHubUser { UserName = email, Email = email, EmailConfirmed = true }, Password)).Succeeded);
            return email;
        }

        private async Task<(string Email, string Key, string[] RecoveryCodes)> CreateTwoFactorUserAsync()
        {
            var email = await CreateUserAsync();
            using var scope = _app.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            var key = (await users.GetAuthenticatorKeyAsync(user))!;
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToArray();
            return (email, key, codes);
        }

        private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.ParseAdd("application/json");
            return client.SendAsync(AccountApiCsrf.AddSpaHeaders(req));
        }
    }
}
