using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// The one way a film-management endpoint applies <see cref="RoleNames.ManageFilmPolicy"/>: load the film's
    /// ownership (404 when the film does not exist), then ask the policy (403 { code: "not_owner" } when the
    /// caller may not manage it). Returns null when the caller may proceed.
    /// 403 rather than 404 for another creator's film: film ids are already public (anonymous catalog and
    /// getMetadata), so a 404 would hide nothing and would make "not yours" indistinguishable from "gone".
    /// </summary>
    public static class FilmManagementGuard
    {
        public const string NotOwnerCode = "not_owner";

        public static async Task<IActionResult?> GuardFilmManagementAsync(this ControllerBase controller,
            Guid videoId, ICreatorRepository creators, IAuthorizationService authorization)
        {
            var film = await creators.GetFilmOwnershipAsync(videoId);
            if (film == null) return controller.NotFound("Video not found");
            var result = await authorization.AuthorizeAsync(controller.User, film, RoleNames.ManageFilmPolicy);
            if (result.Succeeded) return null;
            return controller.StatusCode(StatusCodes.Status403Forbidden,
                new { code = NotOwnerCode, message = "You can only manage your own films." });
        }
    }
}
