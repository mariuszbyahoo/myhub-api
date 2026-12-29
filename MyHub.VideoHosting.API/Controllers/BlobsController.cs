using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Auth;
﻿using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.API.Utils;
using System.Security.Permissions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Infrastructure.Storage;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    [RequireSpaOrigin]
    public class BlobsController : ControllerBase
    {
        private readonly IFilmService _filmService;
        private readonly R2Options _r2;
        private ILogger<BlobsController> _logger;
        private readonly ICreatorRepository _creators;
        private readonly IAuthorizationService _authorization;

        public BlobsController(IFilmService filmService, R2Options r2, ILogger<BlobsController> logger,
            ICreatorRepository creators, IAuthorizationService authorization)
        {
            _filmService = filmService;
            _r2 = r2;
            _logger = logger;
            _creators = creators;
            _authorization = authorization;
        }

        // Public poster URL served ungated by the media Worker (thumbnails/{id}.jpg); null when there is
        // no thumbnail, so the client renders the gradient poster instead.
        private string? ThumbnailUrl(string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                return null;
            return $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }

        // The listing is anonymous-reachable, but we still authenticate the stac JWT when one is present so
        // the tiles can carry the viewer's `owned` flag. The JwtBearer handler only runs for its own scheme,
        // so authenticate it explicitly (same pattern as PlaybackController); an anonymous caller simply
        // gets a null id and every tile stays owned = false. This NEVER changes which films are returned.
        private async Task<string?> ViewerUserId()
        {
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            return auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        }

        [HttpGet]
        [Route("films")]
        public async Task<IActionResult> GetFilms([FromQuery] string search = "", int pageNumber = 1, int pageSize = 24,
            [FromQuery] string? sort = null)
        {
            if (!TryParseSort(sort, out var order))
                return BadRequest("sort must be one of: newest, views, likes");

            var viewer = await ViewerUserId();
            var res = await _filmService.GetFilmsPaginatedResult(search, pageNumber, pageSize, sort: order, viewerUserId: viewer);
            if (res?.Films != null)
                foreach (var f in res.Films) f.ThumbnailUrl = ThumbnailUrl(f.ThumbnailName);

            PerViewerCaching.Apply(Response, viewer);
            return Ok(res);
        }

        // KAN-164: sort=newest|views|likes, case-insensitive. Omitted or empty = newest (the pre-existing order).
        // Numeric strings are rejected so "?sort=1" can't silently select an enum value.
        public static bool TryParseSort(string? sort, out CatalogSort order)
        {
            order = CatalogSort.Newest;
            if (string.IsNullOrWhiteSpace(sort)) return true;
            var s = sort.Trim();
            if (s.Length == 0 || char.IsDigit(s[0]) || s[0] == '-' || s[0] == '+') return false;
            return Enum.TryParse(s, ignoreCase: true, out order) && Enum.IsDefined(order);
        }

        // Admin-only "Marketing" row on /library: lists the promo/marketing-flagged films (the AboutPromoVideos
        // pool the /about carousel + VideoShowcase sections consume). Server-gated (JwtBearer + AdminPolicy) so
        // a non-admin/anonymous caller gets 401/403 and NEVER the list — defense-in-depth behind the client's
        // mount guard. Same FilmTileDto + ThumbnailUrl enrichment as the normal listing, so the row reuses the
        // existing tile. Larger default page size: the promo pool is small and the row shows it all.
        [HttpGet]
        [Route("marketingFilms")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
        public async Task<IActionResult> GetMarketingFilms([FromQuery] string search = "", int pageNumber = 1, int pageSize = 100)
        {
            var viewer = await ViewerUserId();
            var res = await _filmService.GetFilmsPaginatedResult(search, pageNumber, pageSize, marketingOnly: true,
                viewerUserId: viewer);
            if (res?.Films != null)
                foreach (var f in res.Films) f.ThumbnailUrl = ThumbnailUrl(f.ThumbnailName);

            PerViewerCaching.Apply(Response, viewer);
            return Ok(res);
        }

        [HttpGet]
        [Route("getMetadata")]
        public async Task<IActionResult> GetVideoMetadata([FromQuery] string Id)
        {
            Guid videoId;
            if(Guid.TryParse(Id, out videoId))
            {
                // KAN-164: the detail carries the same per-user fields as a tile, for the authenticated viewer only.
                var viewer = await ViewerUserId();
                var res = await _filmService.GetVideoMetadata(videoId, viewer);
                if (res != null)
                {
                    res.ThumbnailUrl = ThumbnailUrl(res.ThumbnailName);
                    PerViewerCaching.Apply(Response, viewer);
                    return Ok(res);
                }
                else
                {
                    return NotFound("Video has not been found");
                }
            }
            else
            {
                return BadRequest("Id should be a valid GUID");
            }
        }

        [HttpPatch]
        [Route("editMetadata")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> EditVideoMetadata([FromBody] VideoMetadataDto metadata)
        {
            if (metadata == null) return BadRequest("Request body is required");
            // Admin: any film. Creator: own films only (CanManageFilm). The owner itself is never editable here —
            // the repository writes Name + Description only.
            var denied = await this.GuardFilmManagementAsync(metadata.Id, _creators, _authorization);
            if (denied != null) return denied;
            // Name + Description only. The access state (public / subscription / price) is changed ONLY via
            // the access service (PUT /Films/{id}/access), which owns the invariant by shape.
            var res = await _filmService.EditVideoMetadata(metadata);
            if (res != null)
            {
                return Ok(res);
            }
            else return NotFound("Video with such an ID has not been found");
        }

        [HttpPost]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<IActionResult> SaveVideoMetadata([FromBody] VideoMetadataDto metadata)
        {
            try
            {
                var res = await _filmService.SaveVideoMetadata(metadata);
                if (res != null)
                {
                    return new CreatedObjectResult(res);
                }
                else { return BadRequest("SaveVideoMetadata returned null!"); };
            }
            catch (Exception ex)
            {
                // Log the exception
                _logger.LogError($"Unexpected error occured on attempt to save video metadata: {ex.Message} ; {ex.InnerException} ; {ex.Source}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpDelete]
        [Route("deleteVideo")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> DeleteVideo(string Id)
        {
            Guid videoId;
            if (!Guid.TryParse(Id, out videoId))
                return BadRequest("Id supplied in an argument is not a valid GUID");
            // Admin: any film. Creator: own films only. Same cleanup path for both (HLS tree, poster, row).
            var denied = await this.GuardFilmManagementAsync(videoId, _creators, _authorization);
            if (denied != null) return denied;
            await _filmService.DeleteVideoBlobWithMetadata(videoId);
            return NoContent();
        }
    }
}
