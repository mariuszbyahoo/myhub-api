using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// KAN-160 likes. PUT /Films/{id}/like and DELETE /Films/{id}/like are idempotent and registered-users-only
    /// (JwtBearer: the stac cookie or a Bearer token). Both answer 200 with the caller's resulting state and the
    /// video's like total; 404 for an unknown video; 401 for an anonymous caller.
    /// </summary>
    [Route("Films")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class FilmLikesController : ControllerBase
    {
        private readonly IVideoLikeService _likes;

        public FilmLikesController(IVideoLikeService likes)
        {
            _likes = likes;
        }

        /// <summary>Response body of PUT/DELETE /Films/{id}/like.</summary>
        public sealed record LikeStateResponse(bool Liked, int LikeCount);

        [HttpPut("{id:guid}/like")]
        public Task<IActionResult> Like(Guid id, CancellationToken ct) => Handle(id, like: true, ct);

        [HttpDelete("{id:guid}/like")]
        public Task<IActionResult> Unlike(Guid id, CancellationToken ct) => Handle(id, like: false, ct);

        private async Task<IActionResult> Handle(Guid id, bool like, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
                return Unauthorized();

            VideoLikeState? state = like
                ? await _likes.LikeAsync(id, userId, ct)
                : await _likes.UnlikeAsync(id, userId, ct);

            if (state == null)
                return NotFound();

            return Ok(new LikeStateResponse(state.Liked, state.LikeCount));
        }
    }
}
