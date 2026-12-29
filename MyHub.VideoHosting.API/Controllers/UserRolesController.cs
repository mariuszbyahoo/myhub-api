using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Admin grants / revokes the creator role. Both calls are idempotent (204 whether or not the user already
    /// had the role) and 404 for an unknown user.
    /// Effect timing: a GRANT reaches the stac at the next token mint (re-login, or the next refresh — the stac
    /// lives 1 h and refresh re-reads roles from the store). A REVOKE stops film management immediately (the
    /// CanManageFilm handler checks the store live); the claim-gated upload endpoints stop at the next refresh.
    /// </summary>
    [ApiController]
    [Route("Users/{userId}/roles/creator")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class UserRolesController : ControllerBase
    {
        private readonly IMyHubUserManager _users;
        private readonly ILogger<UserRolesController> _logger;

        public UserRolesController(IMyHubUserManager users, ILogger<UserRolesController> logger)
        {
            _users = users;
            _logger = logger;
        }

        [HttpPost]
        public async Task<IActionResult> Grant(string userId)
        {
            var user = await _users.FindByIdAsync(userId);
            if (user == null) return NotFound();
            if (await HasCreatorRole(user)) return NoContent();

            var result = await _users.AddToRoleAsync(user, RoleNames.Creator);
            if (!result.Succeeded) return BadRequest(result.Errors.Select(e => e.Description));
            _logger.LogInformation("Creator role granted to user {UserId}", user.Id);
            return NoContent();
        }

        [HttpDelete]
        public async Task<IActionResult> Revoke(string userId)
        {
            var user = await _users.FindByIdAsync(userId);
            if (user == null) return NotFound();
            if (!await HasCreatorRole(user)) return NoContent();

            var result = await _users.RemoveFromRoleAsync(user, RoleNames.Creator);
            if (!result.Succeeded) return BadRequest(result.Errors.Select(e => e.Description));
            _logger.LogInformation("Creator role revoked from user {UserId}", user.Id);
            return NoContent();
        }

        private async Task<bool> HasCreatorRole(MyHub.VideoHosting.DTOs.OAuth.MyHubUserDto user) =>
            (await _users.GetRolesAsync(user)).Any(r => string.Equals(r, RoleNames.Creator, StringComparison.OrdinalIgnoreCase));
    }
}
