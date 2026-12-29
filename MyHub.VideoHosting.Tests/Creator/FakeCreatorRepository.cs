using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;

namespace MyHub.VideoHosting.Tests.Creator
{
    /// <summary>In-memory ICreatorRepository for the self-hosted controller tests. Ids compare case-insensitively,
    /// like the store. <see cref="AnyFilmExists"/> lets the pre-creator admin tests keep using arbitrary film ids
    /// (an unknown id is then an existing, unowned = admin-managed film).</summary>
    internal sealed class FakeCreatorRepository : ICreatorRepository
    {
        public readonly Dictionary<Guid, string?> Owners = new();
        public readonly HashSet<string> Creators = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Users = new(StringComparer.OrdinalIgnoreCase);
        public bool AnyFilmExists { get; set; }

        public Task<FilmOwnership?> GetFilmOwnershipAsync(Guid videoId) =>
            Task.FromResult<FilmOwnership?>(Owners.TryGetValue(videoId, out var o)
                ? new FilmOwnership(videoId, o)
                : AnyFilmExists ? new FilmOwnership(videoId, null) : null);

        public Task<bool> IsOwnerAsync(Guid videoId, string? userId) =>
            Task.FromResult(Owners.TryGetValue(videoId, out var o) && new FilmOwnership(videoId, o).IsOwnedBy(userId));

        public Task<FilmsPaginatedResultDto> GetOwnedFilmsAsync(string ownerUserId, int pageNumber, int pageSize) =>
            Task.FromResult(new FilmsPaginatedResultDto
            {
                Films = Owners.Where(kv => string.Equals(kv.Value, ownerUserId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => new FilmTileDto(kv.Key, kv.Key.ToString(), "", "", "", "", "")).ToList(),
                CurrentPage = pageNumber,
                TotalPages = 1,
            });

        public Task<bool> IsUserInRoleAsync(string? userId, string role) =>
            Task.FromResult(userId != null && role == "creator" && Creators.Contains(userId));

        public Task<string?> ResolveUserIdAsync(string? userId) =>
            Task.FromResult(userId != null && Users.Contains(userId) ? userId.ToLowerInvariant() : null);
    }
}
