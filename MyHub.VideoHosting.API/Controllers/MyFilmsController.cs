using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// GET /Films/mine — the caller's OWN films (OwnerId = caller), newest first: the creator's "My films" list.
    /// An admin gets the films they uploaded themselves; the full catalog stays on /Blobs/films. Includes
    /// /about promo films (a management list, not a browse list).
    /// </summary>
    [ApiController]
    [Route("Films")]
    public class MyFilmsController : ControllerBase
    {
        private readonly ICreatorRepository _creators;
        private readonly R2Options _r2;

        public MyFilmsController(ICreatorRepository creators, R2Options r2)
        {
            _creators = creators;
            _r2 = r2;
        }

        [HttpGet("mine")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> GetMine([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 24)
        {
            var userId = RoleClaims.UserId(User);
            if (userId == null) return Unauthorized();
            pageSize = Math.Clamp(pageSize, 1, 100);

            var res = await _creators.GetOwnedFilmsAsync(userId, pageNumber, pageSize);
            foreach (var f in res.Films)
                if (!string.IsNullOrWhiteSpace(f.ThumbnailName) && !string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                    f.ThumbnailUrl = $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{f.ThumbnailName}";

            PerViewerCaching.Apply(Response, userId);
            return Ok(res);
        }
    }
}
