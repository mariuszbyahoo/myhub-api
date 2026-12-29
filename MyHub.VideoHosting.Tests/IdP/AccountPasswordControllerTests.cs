using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.API.Auth.AccountApi.AccountPasswordController;
using static MyHub.VideoHosting.Tests.IdP.AccountApiFakes;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-237 (RR-API-16): reset-password at the handler level. The HTTP contract against a real database is pinned in
    // IntegrationTests/AccountPasswordResetTests.
    public class AccountPasswordControllerTests
    {
        [Fact]
        public async Task ResetPassword_trims_the_email_and_the_code_before_using_them()
        {
            var h = new Harness();
            var user = h.Users.Seed("viewer@example.com");

            Assert.IsType<NoContentResult>(await h.Controller.ResetPassword(
                new ResetPasswordRequest("  viewer@example.com ", " " + Encode("reset-" + user.Id) + "\t", "N3w-passw0rd!")));

            Assert.Equal(new[] { (user.Id, "reset-" + user.Id, "N3w-passw0rd!") }, h.Reset.Calls);
        }

        [Fact]
        public async Task ResetPassword_with_an_empty_code_hands_an_empty_token_to_the_reset_service()
        {
            var h = new Harness();
            var user = h.Users.Seed("viewer@example.com");
            h.Reset.Result = IdentityResult.Failed(new IdentityErrorDescriber().InvalidToken());

            AssertProblem(await h.Controller.ResetPassword(new ResetPasswordRequest("viewer@example.com", "", "N3w-passw0rd!")),
                StatusCodes.Status400BadRequest, AccountErrorCodes.InvalidOrExpiredLink);
            Assert.Equal((user.Id, "", "N3w-passw0rd!"), Assert.Single(h.Reset.Calls));
        }

        [Fact]
        public async Task ResetPassword_matches_the_email_case_insensitively()
        {
            var h = new Harness();
            var user = h.Users.Seed("Viewer@Example.com");

            Assert.IsType<NoContentResult>(await h.Controller.ResetPassword(
                new ResetPasswordRequest("viewer@example.COM", Encode("reset-" + user.Id), "N3w-passw0rd!")));
        }

        // ================= scaffolding =================

        private sealed class Harness
        {
            public FakeAccountUsers Users { get; } = new();
            public FakeReset Reset { get; } = new();
            public AccountPasswordController Controller { get; }

            public Harness()
            {
                var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
                Controller = new AccountPasswordController(
                    Users, Reset, AccountLinkBuilderTests.Builder(), new InlineAccountMail(), Limiter(),
                    new KeyLocalizer<AccountPasswordController>(), Config(), NullLogger<AccountPasswordController>.Instance)
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } },
                };
            }
        }

        private sealed class FakeReset : IAccountPasswordResetService
        {
            public IdentityResult Result { get; set; } = IdentityResult.Success;
            public List<(Guid UserId, string Token, string Password)> Calls { get; } = new();

            public Task<IdentityResult> ResetPasswordAsync(Guid userId, string token, string newPassword)
            {
                Calls.Add((userId, token, newPassword));
                return Task.FromResult(Result);
            }
        }
    }
}
