using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // GET /Entitlements/mine: only the caller's own entitlements, read by the NameIdentifier of the stac.
    public class EntitlementsControllerTests
    {
        private readonly Recorder<IEntitlementRepository> _repo = Recorder<IEntitlementRepository>.Create();

        private EntitlementsController Controller(params Claim[] claims) => new(_repo.Proxy)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")) },
            },
        };

        [Fact]
        public async Task GetMine_returns_the_callers_entitlements()
        {
            IReadOnlyList<EntitlementInfo> owned = new[] { new EntitlementInfo { Id = Guid.NewGuid(), TargetType = ContentTargetType.Video, TargetId = Guid.NewGuid() } };
            _repo.Returns[nameof(IEntitlementRepository.GetUserEntitlements)] = Task.FromResult(owned);

            var result = await Controller(new Claim(ClaimTypes.NameIdentifier, "user-1")).GetMine();

            Assert.Same(owned, Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal("user-1", Assert.Single(_repo.Calls).Args[0]);
        }

        [Fact]
        public async Task GetMine_without_a_user_id_is_401_and_reads_nothing()
        {
            var result = await Controller(new Claim(ClaimTypes.Email, "a@b.c")).GetMine();

            Assert.IsType<UnauthorizedResult>(result.Result);
            Assert.Empty(_repo.Calls);
        }

        [Fact]
        public async Task GetMine_with_a_blank_user_id_is_401()
            => Assert.IsType<UnauthorizedResult>((await Controller(new Claim(ClaimTypes.NameIdentifier, "  ")).GetMine()).Result);

        [Fact]
        public async Task GetMine_with_no_entitlements_is_200_with_an_empty_list()
        {
            IReadOnlyList<EntitlementInfo> none = Array.Empty<EntitlementInfo>();
            _repo.Returns[nameof(IEntitlementRepository.GetUserEntitlements)] = Task.FromResult(none);

            var result = await Controller(new Claim(ClaimTypes.NameIdentifier, "user-1")).GetMine();

            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<EntitlementInfo>>(Assert.IsType<OkObjectResult>(result.Result).Value));
        }

        [Fact]
        public async Task GetMine_passes_the_user_id_exactly_as_the_token_carries_it()
        {
            await Controller(new Claim(ClaimTypes.NameIdentifier, "ABC-Upper")).GetMine();

            Assert.Equal("ABC-Upper", Assert.Single(_repo.Calls).Args[0]);
        }
    }
}
