using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Authorization;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>"May the caller manage (edit / set access / replace thumbnail / delete) this film?"</summary>
    public sealed class ManageFilmRequirement : IAuthorizationRequirement { }

    /// <summary>
    /// THE single ownership decision for film management (policy <see cref="RoleNames.ManageFilmPolicy"/>,
    /// resource <see cref="FilmOwnership"/>):
    ///   • admin role claim  -> any film (same claim-based admin as every other admin endpoint);
    ///   • otherwise         -> the caller holds the creator role IN THE STORE right now (so a revoke bites
    ///                          immediately, not at the next token refresh) AND owns the film.
    /// A film with no owner (legacy / admin upload) is therefore admin-only. Controllers never re-implement
    /// this; they load the FilmOwnership (404 if missing) and ask IAuthorizationService.
    /// </summary>
    public sealed class FilmOwnershipHandler : AuthorizationHandler<ManageFilmRequirement, FilmOwnership>
    {
        private readonly ICreatorRepository _creators;

        public FilmOwnershipHandler(ICreatorRepository creators)
        {
            _creators = creators;
        }

        protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context,
            ManageFilmRequirement requirement, FilmOwnership film)
        {
            if (RoleClaims.IsAdmin(context.User))
            {
                context.Succeed(requirement);
                return;
            }

            var userId = RoleClaims.UserId(context.User);
            if (userId == null || !film.IsOwnedBy(userId)) return;
            if (!RoleClaims.HasRole(context.User, RoleNames.Creator)) return;
            if (await _creators.IsUserInRoleAsync(userId, RoleNames.Creator))
                context.Succeed(requirement);
        }
    }
}

namespace MyHub.VideoHosting.API.Auth
{
    public static class FilmManagementAuthorizationExtensions
    {
        /// <summary>Registers the CanManageFilm policy and its handler. Program.cs and the self-hosted controller
        /// tests both call this, so the tests exercise the production registration.</summary>
        public static IServiceCollection AddFilmManagementAuthorization(this IServiceCollection services)
        {
            services.AddAuthorization(options =>
                options.AddPolicy(RoleNames.ManageFilmPolicy, p => p.AddRequirements(new ManageFilmRequirement())));
            services.AddScoped<IAuthorizationHandler, FilmOwnershipHandler>();
            return services;
        }
    }
}
