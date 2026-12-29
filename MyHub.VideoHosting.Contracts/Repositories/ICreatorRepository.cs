using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.Films;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>The reads the creator role needs: film ownership, a creator's own films, and live role
    /// membership. Kept apart from IFilmsRepository / IUsersRepository so the ownership rules live in one place.</summary>
    public interface ICreatorRepository
    {
        /// <summary>The film's ownership, or null when the film does not exist.</summary>
        Task<FilmOwnership?> GetFilmOwnershipAsync(Guid videoId);

        /// <summary>True iff <paramref name="userId"/> (any case) owns the film. False for anonymous / unowned.</summary>
        Task<bool> IsOwnerAsync(Guid videoId, string? userId);

        /// <summary>Films owned by <paramref name="ownerUserId"/>, newest first. Unlike the public catalog this
        /// includes /about promo films — it is a management list, not a browse list.</summary>
        Task<FilmsPaginatedResultDto> GetOwnedFilmsAsync(string ownerUserId, int pageNumber, int pageSize);

        /// <summary>Live role membership from the store (not the cached JWT claim), case-insensitive.</summary>
        Task<bool> IsUserInRoleAsync(string? userId, string role);

        /// <summary>The exact AspNetUsers.Id for a user id given in any case, or null when no such user exists.
        /// Ownership is written through this so the OwnerId FK always holds.</summary>
        Task<string?> ResolveUserIdAsync(string? userId);
    }
}
