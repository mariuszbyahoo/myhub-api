using System;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// One row of GET /api/announcements/history: "something you were sent", regardless of whether it is
    /// still current. Same allow-list discipline as <see cref="ActiveAnnouncementDto"/> — it withholds
    /// <c>Source</c> and <c>CreatedByUserId</c>, which are admin-facing, so a column added to the entity
    /// later cannot reach a reader just by existing.
    ///
    /// <para>
    /// The one field <see cref="ActiveAnnouncementDto"/> has no use for is <see cref="DismissedAtUtc"/>:
    /// /active removes dismissed rows outright, while history KEEPS them and says when they were
    /// dismissed. That difference is why this is its own type rather than a flag bolted onto the other —
    /// the popup's payload must not grow a field it would then have to ignore.
    /// </para>
    /// </summary>
    public class AnnouncementHistoryItemDto
    {
        /// <summary>The id the caller posts back to /api/announcements/{id}/dismiss.</summary>
        public Guid Id { get; set; }

        public AnnouncementKind Kind { get; set; }

        /// <summary>
        /// ONE language, already resolved — a plain string, never the stored <c>LocalizedText</c> map.
        /// Same <c>?lang=</c> parameter and same never-error fallback as <see cref="ActiveAnnouncementDto"/>.
        /// </summary>
        public string Title { get; set; } = string.Empty;

        /// <summary>
        /// Markdown in the resolved language, rendered by the SPA. Server-side this is opaque text: it is
        /// never interpreted here, and the renderer on the other side is responsible for not executing what
        /// it contains.
        /// </summary>
        public string BodyMarkdown { get; set; } = string.Empty;

        public AnnouncementSeverity Severity { get; set; }
        public DateTime PublishFromUtc { get; set; }

        /// <summary>
        /// When it stopped being current, or NULL for an evergreen notice. Present so the reader can tell
        /// a lapsed maintenance window from an upcoming one — it does NOT filter this list.
        /// </summary>
        public DateTime? ExpiresUtc { get; set; }

        public DateTime? WindowStartUtc { get; set; }
        public DateTime? WindowEndUtc { get; set; }

        /// <summary>
        /// When THIS caller dismissed it, or NULL if they never did. The whole point of the history list
        /// is that a dismissal hides the popup without destroying access to what it said.
        /// </summary>
        public DateTime? DismissedAtUtc { get; set; }
    }
}
