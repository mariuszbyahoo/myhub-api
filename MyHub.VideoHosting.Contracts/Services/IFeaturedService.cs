using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>Curates the editorial "Polecane" (Featured) shelf. See <c>IFeaturedRepository</c>.</summary>
    public interface IFeaturedService
    {
        /// <summary>The ordered shelf. <paramref name="viewerUserId"/> (null when anonymous) only stamps
        /// <c>FilmTileDto.Owned</c>; the shelf itself is the same for everyone.</summary>
        Task<List<FilmTileDto>> GetOrderedAsync(string? viewerUserId = null);
        Task<List<Guid>> GetOrderedIdsAsync();
        Task<bool> AddAsync(Guid videoId);
        Task RemoveAsync(Guid videoId);
        Task SetOrderAsync(IList<Guid> orderedVideoIds);
    }
}
