using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>
    /// A catalog tile (exactly the fields of <see cref="FilmTileDto"/>, including <c>durationSeconds</c>) plus the
    /// caller's watch progress on it (KAN-162, GET /me/progress).
    /// </summary>
    public class ProgressTileDto : FilmTileDto
    {
        /// <summary>The saved position in whole seconds (already clamped to [0, durationSeconds]).</summary>
        public int PositionSeconds { get; set; }

        /// <summary>TRUE when the position is at or past 95 % of <see cref="FilmTileDto.DurationSeconds"/>. Always
        /// false when the duration is unknown. Finished videos never appear in the <c>inProgress=true</c> list.</summary>
        public bool Finished { get; set; }

        /// <summary>When the position was last saved (UTC, ISO 8601). The list is ordered by this, most recent first.</summary>
        public DateTime UpdatedAt { get; set; }

        public ProgressTileDto(Guid id, string name, string description, string thumbnailName, string length, string createdOn, string blobUrl)
            : base(id, name, description, thumbnailName, length, createdOn, blobUrl)
        {
        }
    }

    /// <summary>One page of GET /me/progress. Same paging fields as <see cref="FilmsPaginatedResultDto"/>.</summary>
    public class ProgressPaginatedResultDto
    {
        public IEnumerable<ProgressTileDto> Films { get; set; } = new List<ProgressTileDto>();
        public int CurrentPage { get; set; }
        public int TotalPages { get; set; }
        public bool HasMore { get; set; }
    }
}
