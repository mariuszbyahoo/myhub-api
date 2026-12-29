using System;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// What GET /api/announcements/active returns: a HAND-PICKED projection of the row, not the full
    /// <see cref="AnnouncementDto"/>. Same reasoning as GET /Settings/public — an allow-list means a
    /// column added to the entity later cannot leak to a reader by default. Concretely it withholds
    /// <c>CreatedByUserId</c> (an internal Identity user id) and <c>Source</c> (who authored a notice is
    /// the vendor's business, not the reader's).
    /// </summary>
    public class ActiveAnnouncementDto
    {
        /// <summary>The id the caller posts back to /api/announcements/{id}/dismiss.</summary>
        public Guid Id { get; set; }

        public string? Slug { get; set; }
        public AnnouncementKind Kind { get; set; }

        /// <summary>
        /// ONE language, already resolved — a plain string, never the <c>LocalizedText</c> map the row is
        /// stored as. The popup should not have to know that shape exists. Which language is decided by the
        /// <c>?lang=</c> query parameter, falling back to the instance's DefaultLanguage when the requested
        /// one was never authored (see <c>LocalizedText.Resolve</c>); it never errors.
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
        public DateTime? ExpiresUtc { get; set; }
        public DateTime? WindowStartUtc { get; set; }
        public DateTime? WindowEndUtc { get; set; }
    }
}
