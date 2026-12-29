using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace MyHub.VideoHosting.Tests.Creator
{
    // FilmManagementGuard.GuardFilmManagementAsync called directly: 404 for a missing film, 403 not_owner when the
    // ManageFilm policy refuses, null (proceed) when it allows.
    public class FilmManagementGuardTests
    {
        private readonly FakeCreatorRepository _creators = new();
        private readonly FakeAuthorization _authorization = new();
        private readonly Probe _controller = new();

        public FilmManagementGuardTests()
        {
            _controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "creator-1") }, "Test")),
                },
            };
        }

        private Task<IActionResult?> Guard(Guid videoId) => _controller.GuardFilmManagementAsync(videoId, _creators, _authorization);

        [Fact]
        public async Task An_allowed_caller_proceeds()
        {
            var film = Guid.NewGuid();
            _creators.Owners[film] = "creator-1";
            _authorization.Allow = true;

            Assert.Null(await Guard(film));
        }

        [Fact]
        public async Task A_missing_film_is_404_and_the_policy_is_not_asked()
        {
            var result = await Guard(Guid.NewGuid());

            var notFound = Assert.IsType<NotFoundObjectResult>(result);
            Assert.Equal("Video not found", notFound.Value);
            Assert.Empty(_authorization.Requests);
        }

        [Fact]
        public async Task A_refused_caller_gets_403_not_owner()
        {
            var film = Guid.NewGuid();
            _creators.Owners[film] = "someone-else";
            _authorization.Allow = false;

            var result = Assert.IsType<ObjectResult>(await Guard(film));

            Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
            var code = result.Value!.GetType().GetProperty("code")!.GetValue(result.Value);
            Assert.Equal(FilmManagementGuard.NotOwnerCode, code);
        }

        [Fact]
        public async Task The_policy_is_asked_with_the_loaded_ownership_and_the_callers_principal()
        {
            var film = Guid.NewGuid();
            _creators.Owners[film] = "creator-1";
            _authorization.Allow = true;

            await Guard(film);

            var (user, resource, policy) = Assert.Single(_authorization.Requests);
            Assert.Equal(RoleNames.ManageFilmPolicy, policy);
            Assert.Equal(new FilmOwnership(film, "creator-1"), resource);
            Assert.Equal("creator-1", user.FindFirstValue(ClaimTypes.NameIdentifier));
        }

        [Fact]
        public async Task An_unowned_admin_managed_film_is_still_decided_by_the_policy()
        {
            _creators.AnyFilmExists = true; // existing film with OwnerId null
            _authorization.Allow = false;

            var result = Assert.IsType<ObjectResult>(await Guard(Guid.NewGuid()));

            Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
            Assert.Null(((FilmOwnership)Assert.Single(_authorization.Requests).Resource!).OwnerId);
        }

        [Fact]
        public async Task The_empty_guid_is_an_ordinary_missing_film()
            => Assert.IsType<NotFoundObjectResult>(await Guard(Guid.Empty));

        private sealed class Probe : ControllerBase { }

        private sealed class FakeAuthorization : IAuthorizationService
        {
            public bool Allow;
            public readonly List<(ClaimsPrincipal User, object? Resource, string Policy)> Requests = new();

            public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            {
                Requests.Add((user, resource, policyName));
                return Task.FromResult(Allow ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            }

            public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
                => throw new NotSupportedException();
        }
    }
}
