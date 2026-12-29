using MyHub.VideoHosting.DTOs.Localization;
using System;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// The FULL announcement row, as the admin CRUD surface sees it. Deliberately NOT what
    /// GET /api/announcements/active returns — that route projects <see cref="ActiveAnnouncementDto"/>
    /// instead, so <see cref="Source"/> and <see cref="CreatedByUserId"/> (an internal user id) can never
    /// reach a non-admin reader just because a field was added here later.
    /// </summary>
    public class AnnouncementDto
    {
        public Guid Id { get; set; }

        /// <summary>
        /// Stable human-readable key, unique when present. Set for seeded rows (it IS the seeder's
        /// idempotency key); NULL is allowed and normal for admin-created rows, which need no such key.
        /// </summary>
        public string? Slug { get; set; }

        public AnnouncementKind Kind { get; set; }

        /// <summary>
        /// The FULL per-language map, not one resolved string — this DTO is the admin editor's shape, and
        /// the editor has to show and write every language. The reader-facing
        /// <see cref="ActiveAnnouncementDto"/>/<see cref="AnnouncementHistoryItemDto"/> carry a plain
        /// string instead, so the SPA's popup never has to know this shape exists.
        /// </summary>
        public LocalizedText Title { get; set; } = new();

        /// <summary>Markdown source per language. Same admin-only reasoning as <see cref="Title"/>.</summary>
        public LocalizedText BodyMarkdown { get; set; } = new();

        /// <summary>When the announcement becomes visible. A future value hides it from /active.</summary>
        public DateTime PublishFromUtc { get; set; }

        /// <summary>When it stops being visible. NULL = never expires.</summary>
        public DateTime? ExpiresUtc { get; set; }

        /// <summary>Maintenance window start, for Kind=Maintenance. Purely informational content.</summary>
        public DateTime? WindowStartUtc { get; set; }

        /// <summary>Maintenance window end, for Kind=Maintenance. Purely informational content.</summary>
        public DateTime? WindowEndUtc { get; set; }

        public AnnouncementAudience Audience { get; set; }
        public AnnouncementSeverity Severity { get; set; }
        public AnnouncementSource Source { get; set; }
        public DateTime CreatedAtUtc { get; set; }

        /// <summary>
        /// The admin who last wrote this row through the CRUD surface. NULL for seeded rows that no
        /// human has touched. Admin-only by construction (this DTO is never returned to a viewer).
        /// </summary>
        public string? CreatedByUserId { get; set; }
    }
}
