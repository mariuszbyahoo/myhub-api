using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // End-to-end OAuth2/PKCE against the REAL booted API + Postgres. Drives /auth/token (authorization_code
    // and refresh_token grants) and /auth/authorize through the actual controller, DI, repositories and DB.
    // The authorize step is auth-gated (needs an Identity cookie), so the happy-path token exchange is
    // exercised by seeding a valid authorization code straight into the DB and POSTing /auth/token — the same
    // rows /auth/authorize would have written. Rejection paths each get their own fact.
    [Collection("app")]
    public class OAuthFlowTests
    {
        private readonly AppFixture _app;
        public OAuthFlowTests(AppFixture app) => _app = app;

        private static readonly Guid ClientGuid = Guid.Parse(AppFixture.ClientId);
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";
        // A high-entropy PKCE code_verifier and the S256 challenge derived from it.
        private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-verifier-material";

        private static string S256(string verifier)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(verifier)))
                .Replace('+', '-').Replace('/', '_').Replace("=", "");
        }

        private async Task EnsureClientSeeded()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.OAuthClients.AnyAsync(c => c.Id == ClientGuid))
            {
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = ClientGuid,
                    ClientSecret = "integration-secret",
                    RedirectUri = RedirectUri,
                    AllowedScopes = new List<AllowedScope>
                    {
                        new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = ClientGuid }
                    }
                });
                await db.SaveChangesAsync();
            }
        }

        private async Task<string> SeedAuthCode(string verifier, string method = "S256", DateTime? expiration = null)
        {
            await EnsureClientSeeded();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var admin = await db.Users.FirstAsync(u => u.Email == AppFixture.AdminEmail);
            var code = "int-code-" + Guid.NewGuid().ToString("N");
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(),
                Code = code,
                ClientId = ClientGuid.ToString(),
                UserId = admin.Id,
                RedirectUri = RedirectUri,
                CodeChallenge = S256(verifier),
                CodeChallengeMethod = method,
                Expiration = expiration ?? DateTime.UtcNow.AddMinutes(1),
            });
            await db.SaveChangesAsync();
            return code;
        }

        // Clears the admin's refresh tokens (isolation between facts) then seeds exactly one, in its own family.
        private async Task SeedSingleRefreshToken(string token, bool revoked = false, DateTime? expires = null)
        {
            await EnsureClientSeeded();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var admin = await db.Users.FirstAsync(u => u.Email == AppFixture.AdminEmail);
            var existing = await db.RefreshTokens.Where(t => t.UserId == admin.Id).ToListAsync();
            db.RefreshTokens.RemoveRange(existing);
            db.RefreshTokens.Add(new RefreshTokenDAO
            {
                Id = Guid.NewGuid(),
                Token = token,
                UserId = admin.Id,
                CreatedAt = DateTime.UtcNow,
                Expires = expires ?? DateTime.UtcNow.AddHours(8),
                IsRevoked = revoked,
                FamilyId = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        // ============================ login CSRF: the Origin rule ============================

        // Both grants set the session cookies, so a foreign page must not be able to complete either one.
        public static TheoryData<string?> RefusedOrigins => new() { null, "null", "https://evil.test", "https://spa.test.local.evil.test", "http://spa.test.local" };

        private async Task<HttpResponseMessage> PostTokenFrom(string? origin, string? cookie, params (string k, string v)[] fields)
        {
            using var client = _app.CreateRawClient();
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/token") { Content = TokenForm(fields) };
            if (origin != null) request.Headers.Add("Origin", origin);
            if (cookie != null) request.Headers.Add("Cookie", cookie);
            return await client.SendAsync(request);
        }

        private Task<HttpResponseMessage> ExchangeCodeFrom(string? origin, string code) => PostTokenFrom(origin, null,
            ("grant_type", "authorization_code"), ("code", code), ("redirect_uri", RedirectUri),
            ("client_id", AppFixture.ClientId), ("code_verifier", Verifier));

        private Task<HttpResponseMessage> RefreshFrom(string? origin, string refreshToken) => PostTokenFrom(origin, "ltrt=" + refreshToken,
            ("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId));

        private static async Task AssertRefusedWithoutCookies(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("csrf_failed", await response.Content.ReadAsStringAsync());
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        [Theory]
        [MemberData(nameof(RefusedOrigins))]
        public async Task Code_exchange_needs_the_spa_origin_and_a_refusal_leaves_the_code_usable(string? origin)
        {
            var code = await SeedAuthCode(Verifier);

            await AssertRefusedWithoutCookies(await ExchangeCodeFrom(origin, code));

            // Origin alone is enough: RFC 6749 clients send no X-CSRF.
            Assert.Equal(HttpStatusCode.OK, (await ExchangeCodeFrom(AccountApiCsrf.SpaOrigin, code)).StatusCode);
        }

        [Theory]
        [MemberData(nameof(RefusedOrigins))]
        public async Task Refresh_needs_the_spa_origin_and_a_refusal_does_not_rotate_the_token(string? origin)
        {
            var token = "csrf-refresh-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(token);

            await AssertRefusedWithoutCookies(await RefreshFrom(origin, token));

            Assert.Equal(HttpStatusCode.OK, (await RefreshFrom(AccountApiCsrf.SpaOrigin, token)).StatusCode);
        }

        private static FormUrlEncodedContent TokenForm(params (string k, string v)[] fields)
            => new(fields.Select(f => new KeyValuePair<string, string>(f.k, f.v)));

        private static void AssertValidStac(string accessToken)
        {
            var principal = new JwtSecurityTokenHandler().ValidateToken(accessToken, new TokenValidationParameters
            {
                ValidateIssuer = false, // issuer is the runtime host base URL; not asserted here
                ValidateAudience = true,
                ValidAudience = AppFixture.ClientId.ToUpperInvariant(),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AppFixture.JwtSecretKey)),
            }, out _);
            Assert.NotNull(principal.Identity);
        }

        private static async Task<string> ReadError(HttpResponseMessage res)
        {
            var body = await res.Content.ReadAsStringAsync();
            try { return JsonDocument.Parse(body).RootElement.GetProperty("error").GetString() ?? body; }
            catch { return body; }
        }

        // ============================ authorization_code grant ============================

        [Fact]
        public async Task Token_authorization_code_happy_path_returns_valid_stac_and_sets_cookies()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
            Assert.Equal("Bearer", doc.RootElement.GetProperty("token_type").GetString());
            Assert.Equal(3600, doc.RootElement.GetProperty("expires_in").GetInt32());
            AssertValidStac(accessToken);

            Assert.True(res.Headers.TryGetValues("Set-Cookie", out var cookies));
            AssertTokenCookies(cookies!);
        }

        // SameSite=Lax is enough because the SPA is same-site with the API (AuthOptions refuses to start otherwise).
        private static void AssertTokenCookies(IEnumerable<string> setCookies)
        {
            foreach (var name in new[] { "stac=", "ltrt=" })
            {
                var cookie = Assert.Single(setCookies, c => c.StartsWith(name));
                Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task Token_authorization_code_with_wrong_verifier_is_400_invalid_grant()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", "a-completely-different-verifier-000000000000")));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(res));
        }

        [Fact]
        public async Task Token_authorization_code_expired_is_400_invalid_grant()
        {
            var code = await SeedAuthCode(Verifier, expiration: DateTime.UtcNow.AddMinutes(-5));

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(res));
        }

        [Fact]
        public async Task Token_authorization_code_unknown_code_is_400_invalid_grant()
        {
            await EnsureClientSeeded();

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", "no-such-code-ever-issued"),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(res));
        }

        private static FormUrlEncodedContent CodeExchangeForm(string code) => TokenForm(
            ("grant_type", "authorization_code"),
            ("code", code),
            ("redirect_uri", RedirectUri),
            ("client_id", AppFixture.ClientId),
            ("code_verifier", Verifier));

        [Fact]
        public async Task Token_authorization_code_is_single_use_replay_is_400_invalid_grant()
        {
            var code = await SeedAuthCode(Verifier);

            var first = await _app.Client.PostAsync("/auth/token", CodeExchangeForm(code));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            // Redemption deleted the row...
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.False(await db.AuthorizationCodes.AnyAsync(c => c.Code == code));
            }

            // ...so the same code inside its TTL is rejected (RFC 6749 §4.1.2).
            var replay = await _app.Client.PostAsync("/auth/token", CodeExchangeForm(code));
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(replay));
            Assert.False(replay.Headers.TryGetValues("Set-Cookie", out var cookies)
                && cookies.Any(c => c.StartsWith("stac=") || c.StartsWith("ltrt=")));
        }

        [Fact]
        public async Task Token_authorization_code_concurrent_redemptions_yield_exactly_one_success()
        {
            var code = await SeedAuthCode(Verifier);

            var responses = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => _app.Client.PostAsync("/auth/token", CodeExchangeForm(code))));

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
            foreach (var loser in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
            {
                Assert.Equal(HttpStatusCode.BadRequest, loser.StatusCode);
                Assert.Equal("invalid_grant", await ReadError(loser));
            }
        }

        [Fact]
        public async Task Token_authorization_code_missing_pkce_verifier_is_400_invalid_request()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", "")));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_request", await ReadError(res));
        }

        [Fact]
        public async Task Token_unsupported_grant_type_is_400()
        {
            await EnsureClientSeeded();

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "client_credentials"),
                ("client_id", AppFixture.ClientId)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("unsupported_grant_type", await ReadError(res));
        }

        [Fact]
        public async Task Token_authorization_code_unparseable_client_id_is_400_invalid_request()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", "not-a-guid"),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_request", await ReadError(res));
        }

        [Fact]
        public async Task Token_authorization_code_unknown_client_id_is_400_unauthorised_client()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),                        // a registered redirect_uri...
                ("client_id", Guid.NewGuid().ToString()),             // ...but an unknown client
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("unauthorised_client", await ReadError(res));
        }

        [Fact]
        public async Task Token_authorization_code_unregistered_redirect_uri_is_400()
        {
            var code = await SeedAuthCode(Verifier);

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", "https://attacker.example/steal"),   // not present in the DB
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("Invalid redirect_uri", await res.Content.ReadAsStringAsync());
        }

        // ============================ refresh_token grant ============================

        [Fact]
        public async Task Token_refresh_rotates_the_pair_and_invalidates_the_old_token()
        {
            var oldToken = "int-refresh-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(oldToken);

            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            req.Headers.Add("Cookie", $"ltrt={oldToken}");
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            AssertValidStac(JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!);

            // New stac + ltrt issued...
            Assert.True(res.Headers.TryGetValues("Set-Cookie", out var cookies));
            AssertTokenCookies(cookies!);

            // ...and the OLD refresh token is revoked (kept for reuse detection); the successor is in its family.
            var newLtrt = LtrtFrom(res);
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var oldRow = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Token == oldToken);
            var newRow = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Token == newLtrt);
            Assert.True(oldRow.IsRevoked);
            Assert.False(newRow.IsRevoked);
            Assert.Equal(oldRow.FamilyId, newRow.FamilyId);
            Assert.Equal(oldRow.Expires, newRow.Expires); // no sliding beyond the family's original expiry
        }

        // ---- KAN-152: per-token rotation with family reuse detection (RFC 9700 §4.14.2) ----

        private static string LtrtFrom(HttpResponseMessage res)
        {
            Assert.True(res.Headers.TryGetValues("Set-Cookie", out var cookies));
            var c = cookies!.Single(x => x.StartsWith("ltrt="));
            return c.Substring("ltrt=".Length, c.IndexOf(';') - "ltrt=".Length);
        }

        private async Task<HttpResponseMessage> RefreshWith(string ltrt)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            req.Headers.Add("Cookie", $"ltrt={ltrt}");
            return await _app.Client.SendAsync(req);
        }

        // A real login (authorization_code grant) per device: each starts its own family.
        private async Task<string> LoginDevice()
        {
            var code = await SeedAuthCode(Verifier);
            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return LtrtFrom(res);
        }

        [Fact]
        public async Task Token_refresh_two_devices_refresh_independently()
        {
            var deviceA = await LoginDevice();
            var deviceB = await LoginDevice(); // logging in on B no longer kills A

            var a1 = await RefreshWith(deviceA);
            Assert.Equal(HttpStatusCode.OK, a1.StatusCode);
            var b1 = await RefreshWith(deviceB);
            Assert.Equal(HttpStatusCode.OK, b1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await RefreshWith(LtrtFrom(a1))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await RefreshWith(LtrtFrom(b1))).StatusCode);
        }

        [Fact]
        public async Task Token_refresh_replay_of_a_rotated_token_revokes_that_family_only()
        {
            var deviceA = await LoginDevice();
            var deviceB = await LoginDevice();
            var a1 = await RefreshWith(deviceA);
            Assert.Equal(HttpStatusCode.OK, a1.StatusCode);
            var a1Token = LtrtFrom(a1);

            // Replay of A's rotated token -> invalid_grant, and A's whole family is revoked...
            var replay = await RefreshWith(deviceA);
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(replay));
            var afterReplay = await RefreshWith(a1Token);
            Assert.Equal(HttpStatusCode.BadRequest, afterReplay.StatusCode);

            // ...while device B's family is unaffected.
            Assert.Equal(HttpStatusCode.OK, (await RefreshWith(deviceB)).StatusCode);
        }

        [Fact]
        public async Task Logout_revokes_the_presented_tokens_family_but_not_other_devices()
        {
            var deviceA = await LoginDevice();
            var deviceB = await LoginDevice();
            var a1 = LtrtFrom(await RefreshWith(deviceA));

            var logout = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
            logout.Headers.Add("Cookie", $"ltrt={a1}");
            AccountApiCsrf.AddSpaHeaders(logout);
            Assert.Equal(HttpStatusCode.OK, (await _app.Client.SendAsync(logout)).StatusCode);

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var family = (await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Token == a1)).FamilyId;
                Assert.All(await db.RefreshTokens.AsNoTracking().Where(t => t.FamilyId == family).ToListAsync(),
                    t => Assert.True(t.IsRevoked));
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await RefreshWith(a1)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await RefreshWith(deviceB)).StatusCode);
        }

        [Fact]
        public async Task Token_refresh_reuse_of_a_rotated_token_is_rejected()
        {
            var oldToken = "int-refresh-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(oldToken);

            // First rotation succeeds and revokes oldToken.
            var first = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            first.Headers.Add("Cookie", $"ltrt={oldToken}");
            Assert.Equal(HttpStatusCode.OK, (await _app.Client.SendAsync(first)).StatusCode);

            // Reusing the rotated old token must be rejected (reuse detection -> invalid_grant).
            var reuse = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            reuse.Headers.Add("Cookie", $"ltrt={oldToken}");
            var res = await _app.Client.SendAsync(reuse);

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("invalid_grant", await ReadError(res));
        }

        [Fact]
        public async Task Token_refresh_without_a_cookie_is_rejected()
        {
            await EnsureClientSeeded();

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "refresh_token"),
                ("client_id", AppFixture.ClientId)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        [Fact]
        public async Task Token_refresh_with_a_revoked_token_is_rejected()
        {
            var revoked = "int-refresh-revoked-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(revoked, revoked: true);

            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            req.Headers.Add("Cookie", $"ltrt={revoked}");
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // ============================ /auth/authorize ============================

        // KAN-238 (RR-API-14): an unauthenticated request goes to the SPA login with an opaque login_challenge. The rest
        // of the chain, including KAN-223's parameter-injection case, is covered by LoginChallengeTests.
        [Fact]
        public async Task Authorize_unauthenticated_redirects_to_the_spa_login_with_a_challenge()
        {
            await EnsureClientSeeded();
            using var client = _app.CreateClient(allowAutoRedirect: false);

            var url = $"/auth/authorize?client_id={AppFixture.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                      $"&response_type=code&state=xyz&code_challenge={S256(Verifier)}&code_challenge_method=S256";
            var res = await client.GetAsync(url);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!;
            Assert.Equal(AppFixture.SpaBase + "/account/login", location.GetLeftPart(UriPartial.Path));
            var challenge = HttpUtility.ParseQueryString(location.Query)["login_challenge"];
            Assert.False(string.IsNullOrEmpty(challenge));
            Assert.DoesNotContain("returnUrl", location.ToString());
            Assert.DoesNotContain("Identity/Account/Login", location.ToString());
        }

        [Fact]
        public async Task Authorize_missing_code_challenge_redirects_to_client_with_error()
        {
            await EnsureClientSeeded();
            using var client = _app.CreateClient(allowAutoRedirect: false);

            // No code_challenge -> PKCE required -> RedirectToError back to the client's redirect_uri.
            var url = $"/auth/authorize?client_id={AppFixture.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                      $"&response_type=code&state=xyz";
            var res = await client.GetAsync(url);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!.ToString();
            Assert.StartsWith(RedirectUri, location);
            Assert.Contains("error=invalid_request", location);
        }

        [Fact]
        public async Task Authorize_unparseable_client_id_is_400()
        {
            await EnsureClientSeeded();
            using var client = _app.CreateClient(allowAutoRedirect: false);

            var url = $"/auth/authorize?client_id=not-a-guid&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                      $"&response_type=code&state=xyz&code_challenge={S256(Verifier)}&code_challenge_method=S256";
            var res = await client.GetAsync(url);

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // ============================ non-admin token exchange (subscription policy) ============================

        [Fact]
        public async Task Token_authorization_code_for_a_non_admin_applies_subscription_policy()
        {
            await EnsureClientSeeded();
            string userId;
            var email = "sub-" + Guid.NewGuid().ToString("N") + "@test.local";
            using (var scope = _app.NewScope())
            {
                var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var user = new MyHubUser
                {
                    UserName = email, Email = email, EmailConfirmed = true, StripeCustomerId = "cus_none",
                    SubscriptionStartDateUTC = DateTime.UtcNow.AddYears(-1),
                    SubscriptionEndDateUTC = DateTime.UtcNow.AddYears(-1), // expired -> policy resolves to nonsubscriber
                };
                Assert.True((await userMgr.CreateAsync(user, "Nonsub-Test-Passw0rd")).Succeeded);
                await userMgr.AddToRoleAsync(user, "nonsubscriber");
                userId = user.Id;
            }

            string code;
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                code = "int-code-nonadmin-" + Guid.NewGuid().ToString("N");
                db.AuthorizationCodes.Add(new AuthorizationCode
                {
                    Id = Guid.NewGuid(), Code = code, ClientId = ClientGuid.ToString(), UserId = userId,
                    RedirectUri = RedirectUri, CodeChallenge = S256(Verifier), CodeChallengeMethod = "S256",
                    Expiration = DateTime.UtcNow.AddMinutes(1),
                });
                await db.SaveChangesAsync();
            }

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", RedirectUri),
                ("client_id", AppFixture.ClientId),
                ("code_verifier", Verifier)));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            AssertValidStac(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!);
        }

        // ============================ /auth/isAuthenticated + /auth/logout ============================

        [Fact]
        public async Task IsAuthenticated_with_a_valid_stac_returns_true()
        {
            var stac = _app.MintToken("admin", AppFixture.AdminEmail);

            var req = new HttpRequestMessage(HttpMethod.Get, $"/auth/isAuthenticated?clientId={AppFixture.ClientId}");
            req.Headers.Add("Cookie", $"stac={stac}");
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("isAuthenticated").GetBoolean());
        }

        [Fact]
        public async Task IsAuthenticated_without_a_stac_returns_false()
        {
            var res = await _app.Client.GetAsync($"/auth/isAuthenticated?clientId={AppFixture.ClientId}");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("isAuthenticated").GetBoolean());
        }

        // KAN-151: isAuthenticated is a side-effect-free probe. A missing or expired stac must NOT delete or
        // rotate ltrt — the client then refreshes explicitly via POST /auth/token grant_type=refresh_token.

        [Fact]
        public async Task IsAuthenticated_without_a_stac_leaves_ltrt_alone_and_refresh_grant_then_succeeds()
        {
            var ltrt = "int-probe-nostac-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(ltrt);

            var probe = new HttpRequestMessage(HttpMethod.Get, $"/auth/isAuthenticated?clientId={AppFixture.ClientId}");
            probe.Headers.Add("Cookie", $"ltrt={ltrt}");
            var probeRes = await _app.Client.SendAsync(probe);

            Assert.Equal(HttpStatusCode.OK, probeRes.StatusCode);
            using (var doc = JsonDocument.Parse(await probeRes.Content.ReadAsStringAsync()))
                Assert.False(doc.RootElement.GetProperty("isAuthenticated").GetBoolean());
            AssertNoAuthCookieTouched(probeRes);
            await AssertRefreshTokenStillLive(ltrt);

            // The refresh window survived the probe: an explicit refresh grant with the same ltrt succeeds.
            var refresh = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = TokenForm(("grant_type", "refresh_token"), ("client_id", AppFixture.ClientId))
            };
            refresh.Headers.Add("Cookie", $"ltrt={ltrt}");
            var refreshRes = await _app.Client.SendAsync(refresh);

            Assert.Equal(HttpStatusCode.OK, refreshRes.StatusCode);
            AssertValidStac(JsonDocument.Parse(await refreshRes.Content.ReadAsStringAsync())
                .RootElement.GetProperty("access_token").GetString()!);
        }

        [Fact]
        public async Task IsAuthenticated_with_an_expired_stac_returns_false_without_refreshing_or_deleting_ltrt()
        {
            var ltrt = "int-probe-expired-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(ltrt);

            // Correctly signed, right issuer + audience — only the lifetime is over.
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AppFixture.JwtSecretKey));
            var handler = new JwtSecurityTokenHandler();
            var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
            {
                Subject = new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Email, AppFixture.AdminEmail),
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "admin"),
                }),
                NotBefore = DateTime.UtcNow.AddHours(-3),
                IssuedAt = DateTime.UtcNow.AddHours(-3),
                Expires = DateTime.UtcNow.AddHours(-2),
                Issuer = AppFixture.ApiUrl,
                Audience = AppFixture.ClientId.ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature),
            };
            var expiredStac = handler.WriteToken(handler.CreateToken(descriptor));

            var req = new HttpRequestMessage(HttpMethod.Get, $"/auth/isAuthenticated?clientId={AppFixture.ClientId}");
            req.Headers.Add("Cookie", $"stac={expiredStac}; ltrt={ltrt}");
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
                Assert.False(doc.RootElement.GetProperty("isAuthenticated").GetBoolean());
            // No inline refresh (no new stac/ltrt) and no deletion of ltrt.
            AssertNoAuthCookieTouched(res);
            await AssertRefreshTokenStillLive(ltrt);
        }

        private static void AssertNoAuthCookieTouched(HttpResponseMessage res)
        {
            if (!res.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
            Assert.DoesNotContain(setCookies, c => c.StartsWith("ltrt=") || c.StartsWith("stac="));
        }

        private async Task AssertRefreshTokenStillLive(string token)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Token == token);
            Assert.NotNull(row);
            Assert.False(row!.IsRevoked);
        }

        [Fact]
        public async Task IsAuthenticated_with_a_bad_signature_stac_is_401()
        {
            // A readable JWT signed with the WRONG key: validation throws -> the endpoint returns a clean 401.
            var badKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a-different-32byte+signing-secret-not-the-app-one"));
            var handler = new JwtSecurityTokenHandler();
            var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
            {
                Subject = new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Email, AppFixture.AdminEmail),
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "admin"),
                }),
                Expires = DateTime.UtcNow.AddHours(1),
                Issuer = AppFixture.ApiUrl,
                Audience = AppFixture.ClientId.ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(badKey, SecurityAlgorithms.HmacSha256Signature),
            };
            var stac = handler.WriteToken(handler.CreateToken(descriptor));

            var req = new HttpRequestMessage(HttpMethod.Get, $"/auth/isAuthenticated?clientId={AppFixture.ClientId}");
            req.Headers.Add("Cookie", $"stac={stac}");
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        // ---------------- test backfill: edges of isAuthenticated, authorize and token ----------------

        private async Task<HttpResponseMessage> Probe(string clientId, string? cookie)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"/auth/isAuthenticated?clientId={clientId}");
            if (cookie != null) req.Headers.Add("Cookie", cookie);
            return await _app.Client.SendAsync(req);
        }

        private static async Task<bool> IsAuthenticated(HttpResponseMessage res)
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("isAuthenticated").GetBoolean();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task IsAuthenticated_matches_the_audience_whatever_the_client_id_case(bool upper)
        {
            var clientId = upper ? AppFixture.ClientId.ToUpperInvariant() : AppFixture.ClientId.ToLowerInvariant();

            var res = await Probe(clientId, "stac=" + _app.MintToken("admin", AppFixture.AdminEmail));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.True(await IsAuthenticated(res));
        }

        [Fact]
        public async Task IsAuthenticated_with_a_valid_stac_without_an_email_is_false_and_touches_no_cookie()
        {
            var res = await Probe(AppFixture.ClientId, "stac=" + _app.MintToken("admin", email: null));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.False(await IsAuthenticated(res));
            AssertNoAuthCookieTouched(res);
        }

        [Fact]
        public async Task IsAuthenticated_with_a_stac_that_is_not_a_jwt_is_false_and_touches_no_cookie()
        {
            var res = await Probe(AppFixture.ClientId, "stac=not-a-jwt; ltrt=keep-me");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.False(await IsAuthenticated(res));
            AssertNoAuthCookieTouched(res);
        }

        [Fact]
        public async Task IsAuthenticated_with_a_stac_for_another_client_is_401_and_deletes_both_token_cookies()
        {
            var res = await Probe(Guid.NewGuid().ToString(), "stac=" + _app.MintToken("admin", AppFixture.AdminEmail) + "; ltrt=x");

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            var setCookies = res.Headers.GetValues("Set-Cookie").ToList();
            Assert.Contains(setCookies, c => c.StartsWith("stac=;"));
            Assert.Contains(setCookies, c => c.StartsWith("ltrt=;"));
        }

        private async Task<HttpResponseMessage> AuthorizeWith(string query)
        {
            await EnsureClientSeeded();
            using var client = _app.CreateClient(allowAutoRedirect: false);
            return await client.GetAsync($"/auth/authorize?client_id={AppFixture.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" + query);
        }

        [Theory]
        [InlineData("token")]
        [InlineData("CODE")]
        public async Task Authorize_with_a_response_type_other_than_code_redirects_to_the_client_with_invalid_request(string responseType)
        {
            var res = await AuthorizeWith($"&response_type={responseType}&state=st1&code_challenge={S256(Verifier)}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!.ToString();
            Assert.StartsWith(RedirectUri, location);
            Assert.Contains("error=invalid_request", location);
            Assert.Contains("state=st1", location);
        }

        // RFC 7636 section 4.4.1: a server that supports PKCE answers an unsupported transformation with
        // invalid_request. Only S256 is supported, and the method name is case-sensitive (section 4.3).
        [Theory]
        [InlineData("plain")]          // negative: the method RFC 7636 allows but this server does not support
        [InlineData("s256")]           // edge: the right name in the wrong case
        [InlineData("S256%20")]        // edge: the right name with a trailing space
        [InlineData("SHA256")]         // negative: an unknown method
        public async Task Authorize_with_a_code_challenge_method_other_than_S256_redirects_to_the_client_with_invalid_request(string method)
        {
            var res = await AuthorizeWith($"&response_type=code&state=st5&code_challenge={S256(Verifier)}&code_challenge_method={method}");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!.ToString();
            Assert.StartsWith(RedirectUri, location);
            Assert.Contains("error=invalid_request", location);
            Assert.Contains("state=st5", location);
            Assert.DoesNotContain("login_challenge", location);
        }

        [Fact]
        public async Task Authorize_with_code_challenge_method_S256_goes_on_to_the_spa_login()
        {
            var res = await AuthorizeWith($"&response_type=code&state=st6&code_challenge={S256(Verifier)}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(AppFixture.SpaBase + "/account/login", res.Headers.Location!.GetLeftPart(UriPartial.Path));
        }

        [Fact]
        public async Task Authorize_accepts_an_upper_case_client_id_and_carries_it_in_the_challenge()
        {
            await EnsureClientSeeded();
            using var client = _app.CreateClient(allowAutoRedirect: false);

            var res = await client.GetAsync($"/auth/authorize?client_id={AppFixture.ClientId.ToUpperInvariant()}" +
                $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&response_type=code&state=st3" +
                $"&code_challenge={S256(Verifier)}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(AppFixture.SpaBase + "/account/login", res.Headers.Location!.GetLeftPart(UriPartial.Path));
            Assert.False(string.IsNullOrEmpty(HttpUtility.ParseQueryString(res.Headers.Location.Query)["login_challenge"]));
        }

        [Fact]
        public async Task Authorize_without_a_response_type_redirects_with_unsupported_response_type()
        {
            var res = await AuthorizeWith($"&state=st2&code_challenge={S256(Verifier)}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("error=unsupported_response_type", res.Headers.Location!.ToString());
        }

        [Fact]
        public async Task Authorize_without_a_state_redirects_with_invalid_request_and_is_not_cached()
        {
            var res = await AuthorizeWith($"&response_type=code&code_challenge={S256(Verifier)}&code_challenge_method=S256");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("error=invalid_request", res.Headers.Location!.ToString());
            Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        }

        [Fact]
        public async Task Token_without_a_grant_type_is_400_unsupported_grant_type_and_not_cached()
        {
            await EnsureClientSeeded();

            var res = await _app.Client.PostAsync("/auth/token", TokenForm(("client_id", AppFixture.ClientId)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("unsupported_grant_type", await ReadError(res));
            Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        }

        [Fact]
        public async Task Token_grant_type_is_case_sensitive()
        {
            var token = "case-refresh-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(token);

            var res = await RefreshFrom(AccountApiCsrf.SpaOrigin, token);
            var upper = await PostTokenFrom(AccountApiCsrf.SpaOrigin, "ltrt=" + token,
                ("grant_type", "REFRESH_TOKEN"), ("client_id", AppFixture.ClientId));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, upper.StatusCode);
            Assert.Equal("unsupported_grant_type", await ReadError(upper));
        }

        [Fact]
        public async Task Logout_revokes_the_refresh_token_and_returns_ok()
        {
            var token = "int-logout-" + Guid.NewGuid().ToString("N");
            await SeedSingleRefreshToken(token);

            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
            req.Headers.Add("Cookie", $"ltrt={token}");
            AccountApiCsrf.AddSpaHeaders(req);
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.RefreshTokens.FirstOrDefaultAsync(t => t.Token == token);
            Assert.True(row is null || row.IsRevoked); // revoked (or already swept)
        }
    }
}
