using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MyHub.VideoHosting.API.Auth.AccountApi.AccountSignInController;
using static MyHub.VideoHosting.Tests.IdP.AccountApiFakes;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-235 (RR-API-13): session, second sign-in step and logout at the handler level. The HTTP contract against a
    // real database is pinned in the integration suite.
    public class AccountSignInControllerTests
    {
        private const string Next = "https://api.example.test/auth/authorize?client_id=spa";

        // ---------------- Session ----------------

        [Fact]
        public async Task Session_signed_in_reports_the_email_and_its_confirmation()
        {
            var h = new Harness();
            h.SignIn.Session = new AccountSessionInfo(true, "viewer@example.com", false, true);

            Assert.Equal("{\"authenticated\":true,\"email\":\"viewer@example.com\",\"twoFactorPending\":false,\"emailConfirmed\":true}",
                Wire(await h.Controller.Session()));
        }

        [Fact]
        public async Task Session_anonymous_is_not_authenticated_and_omits_email_and_confirmation()
        {
            var h = new Harness();
            h.SignIn.Session = new AccountSessionInfo(false, null, false, null);

            Assert.Equal("{\"authenticated\":false,\"twoFactorPending\":false}", Wire(await h.Controller.Session()));
        }

        [Fact]
        public async Task Session_half_way_through_2fa_is_not_authenticated_but_two_factor_pending()
        {
            var h = new Harness();
            h.SignIn.Session = new AccountSessionInfo(false, null, true, null);

            var body = AssertOk<SessionResponse>(await h.Controller.Session());

            Assert.False(body.Authenticated);
            Assert.True(body.TwoFactorPending);
        }

        [Fact]
        public async Task Session_with_an_unconfirmed_email_keeps_emailConfirmed_false_on_the_wire()
        {
            var h = new Harness();
            h.SignIn.Session = new AccountSessionInfo(true, "new@example.com", false, false);

            Assert.Contains("\"emailConfirmed\":false", Wire(await h.Controller.Session()));
        }

        [Fact]
        public async Task Session_passes_a_unicode_email_through_unchanged()
        {
            var h = new Harness();
            h.SignIn.Session = new AccountSessionInfo(true, "żółw@przykład.pl", false, true);

            Assert.Equal("żółw@przykład.pl", AssertOk<SessionResponse>(await h.Controller.Session()).Email);
        }

        // ---------------- TwoFactor ----------------

        [Fact]
        public async Task TwoFactor_with_an_empty_login_challenge_signs_in_without_next_and_skips_the_challenge_lookup()
        {
            var h = new Harness();

            var body = AssertOk<SignInResponse>(await h.Controller.TwoFactor(new TwoFactorRequest("123456", true, true, "")));

            Assert.Equal(new SignInResponse(SignedIn, null), body);
            Assert.Empty(h.Challenges.Resolved);
            Assert.Equal(new[] { ("123456", true, true) }, h.SignIn.TwoFactorCalls);
        }

        [Fact]
        public async Task TwoFactor_at_the_per_user_limit_is_429_and_the_code_is_not_checked()
        {
            var h = new Harness(twoFactorPermitLimit: 1);

            AssertOk<SignInResponse>(await h.Controller.TwoFactor(new TwoFactorRequest("123456", false, false, null)));
            AssertRateLimited(await h.Controller.TwoFactor(new TwoFactorRequest("654321", false, false, null)));

            Assert.Single(h.SignIn.TwoFactorCalls);
        }

        // ---------------- Recovery ----------------

        [Fact]
        public async Task Recovery_with_a_valid_code_is_signed_in()
        {
            var h = new Harness();

            Assert.Equal(new SignInResponse(SignedIn, null),
                AssertOk<SignInResponse>(await h.Controller.Recovery(new RecoveryRequest("ABCD-1234", null))));
            Assert.Equal(new[] { "ABCD-1234" }, h.SignIn.RecoveryCalls);
        }

        [Fact]
        public async Task Recovery_with_an_invalid_login_challenge_is_400_and_the_code_is_not_spent()
        {
            var h = new Harness();

            AssertProblem(await h.Controller.Recovery(new RecoveryRequest("ABCD-1234", "expired-challenge")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.LoginChallengeInvalid);
            Assert.Empty(h.SignIn.RecoveryCalls);
        }

        [Fact]
        public async Task Recovery_with_a_valid_login_challenge_returns_next()
        {
            var h = new Harness();
            h.Challenges.Valid["chal-1"] = Next;

            Assert.Equal(new SignInResponse(SignedIn, Next),
                AssertOk<SignInResponse>(await h.Controller.Recovery(new RecoveryRequest("ABCD-1234", "chal-1"))));
        }

        [Fact]
        public async Task Recovery_without_a_partial_sign_in_is_401_two_factor_session_expired()
        {
            var h = new Harness();
            h.SignIn.TwoFactorUserId = null;

            AssertProblem(await h.Controller.Recovery(new RecoveryRequest("ABCD-1234", null)),
                StatusCodes.Status401Unauthorized, AccountErrorCodes.TwoFactorSessionExpired);
            Assert.Empty(h.SignIn.RecoveryCalls);
        }

        [Fact]
        public async Task Recovery_with_an_empty_login_challenge_is_treated_as_none()
        {
            var h = new Harness();

            Assert.Null(AssertOk<SignInResponse>(await h.Controller.Recovery(new RecoveryRequest("ABCD-1234", ""))).Next);
            Assert.Empty(h.Challenges.Resolved);
        }

        // ---------------- Logout ----------------

        [Fact]
        public async Task Logout_twice_is_204_both_times()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.Logout());
            Assert.IsType<NoContentResult>(await h.Controller.Logout());

            Assert.Equal(2, h.Logout.Calls);
        }

        [Fact]
        public async Task Logout_signs_out_the_request_it_was_called_for()
        {
            var h = new Harness();

            Assert.IsType<NoContentResult>(await h.Controller.Logout());

            Assert.Same(h.Controller.HttpContext, h.Logout.LastContext);
        }

        // ================= scaffolding =================

        private sealed class Harness
        {
            public FakeSignIn SignIn { get; } = new();
            public FakeChallenges Challenges { get; } = new();
            public RecordingLogout Logout { get; } = new();
            public AccountSignInController Controller { get; }

            public Harness(int twoFactorPermitLimit = 100)
            {
                var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
                Controller = new AccountSignInController(SignIn, Logout,
                    Limiter(RateLimitingExtensions.Account2faPerUser, twoFactorPermitLimit), Challenges)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } },
                };
            }
        }

        private sealed class FakeSignIn : IAccountSignInService
        {
            public AccountSessionInfo Session { get; set; } = new(false, null, false, null);
            public string? TwoFactorUserId { get; set; } = "user-1";
            public AccountSignInStatus SecondStep { get; set; } = AccountSignInStatus.SignedIn;
            public List<(string Code, bool RememberMe, bool RememberBrowser)> TwoFactorCalls { get; } = new();
            public List<string> RecoveryCalls { get; } = new();

            public Task<AccountSessionInfo> GetSessionAsync() => Task.FromResult(Session);
            public Task<string?> GetTwoFactorUserIdAsync() => Task.FromResult(TwoFactorUserId);
            public Task<AccountSignInStatus> PasswordSignInAsync(string email, string password, bool rememberMe, string? clientIp) => throw new NotImplementedException();

            public Task<AccountSignInStatus> TwoFactorSignInAsync(string code, bool rememberMe, bool rememberBrowser, string? clientIp)
            {
                TwoFactorCalls.Add((code, rememberMe, rememberBrowser));
                return Task.FromResult(SecondStep);
            }

            public Task<AccountSignInStatus> RecoveryCodeSignInAsync(string recoveryCode, string? clientIp)
            {
                RecoveryCalls.Add(recoveryCode);
                return Task.FromResult(SecondStep);
            }
        }

        private sealed class FakeChallenges : ILoginChallengeService
        {
            public Dictionary<string, string> Valid { get; } = new();
            public List<string> Resolved { get; } = new();

            public string Issue(LoginChallengePayload payload) => throw new NotImplementedException();

            public Task<string?> ResolveNextAsync(string loginChallenge)
            {
                Resolved.Add(loginChallenge);
                return Task.FromResult(Valid.TryGetValue(loginChallenge, out var next) ? next : null);
            }
        }
    }
}
