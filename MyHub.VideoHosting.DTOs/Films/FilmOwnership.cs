using System;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>The resource the CanManageFilm policy decides on: a film and its owner (the uploader's
    /// AspNetUsers.Id). A null <see cref="OwnerId"/> means admin-managed — no creator may manage it.</summary>
    public sealed record FilmOwnership(Guid VideoId, string? OwnerId)
    {
        public bool IsOwnedBy(string? userId) =>
            !string.IsNullOrWhiteSpace(OwnerId) && !string.IsNullOrWhiteSpace(userId)
            && string.Equals(OwnerId, userId, StringComparison.OrdinalIgnoreCase);
    }
}
