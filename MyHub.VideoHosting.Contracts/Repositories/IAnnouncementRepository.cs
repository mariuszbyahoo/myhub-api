using MyHub.VideoHosting.DTOs.Announcements;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>
    /// Persists and queries "MyHub news" announcements, their per-user dismissals, and the seed log.
    ///
    /// <para>
    /// The audience rule is NOT decided here: this interface takes the already-resolved set of audiences
    /// the caller belongs to. Working out which audiences a given user is in needs role and
    /// subscription/entitlement state, which is service-layer business, and keeping it out of the
    /// repository is what lets both the read path and the dismiss path share one resolution instead of
    /// each growing its own.
    /// </para>
    /// </summary>
    public interface IAnnouncementRepository
    {
        /// <summary>
        /// The announcements <paramref name="userId"/> should see right now: inside the publish window
        /// (PublishFromUtc &lt;= now AND (ExpiresUtc IS NULL OR ExpiresUtc &gt; now)), addressed to one of
        /// <paramref name="audiences"/>, minus the ones this user has already dismissed. Ordered by
        /// Severity DESC then PublishFromUtc DESC. An empty list is the normal case, not an error.
        ///
        /// <para>
        /// Title and BodyMarkdown come back RESOLVED to <paramref name="language"/> as plain strings, never
        /// as the stored per-language map: the popup should not have to know that shape exists. A row with
        /// no text in the requested language falls back to <paramref name="defaultLanguage"/> and then to
        /// whatever it does have — it never errors and never returns a blank where text exists.
        /// </para>
        /// </summary>
        Task<IReadOnlyList<ActiveAnnouncementDto>> GetActive(
            IReadOnlyCollection<AnnouncementAudience> audiences, string userId, DateTime nowUtc,
            string language, string defaultLanguage, CancellationToken ct = default);

        /// <summary>
        /// Everything ever PUBLISHED to <paramref name="userId"/>: PublishFromUtc &lt;= now and addressed to
        /// one of <paramref name="audiences"/> — and deliberately NO expiry term, which is the entire
        /// difference from <see cref="GetActive"/>. Dismissed rows are KEPT, carrying their
        /// DismissedAtUtc; dismissal hides the popup, it must never destroy access to what it said.
        ///
        /// <para>
        /// Ordered PublishFromUtc DESC then Id DESC. Keyset paging: pass the previous page's last row as
        /// <paramref name="afterPublishFromUtc"/>/<paramref name="afterId"/> to continue strictly after it.
        /// </para>
        /// <para>
        /// Returns up to <paramref name="take"/> PLUS ONE row. The extra is the has-more probe — the
        /// caller trims it and turns it into the next cursor, which is cheaper than a second COUNT query
        /// for a list this small.
        /// </para>
        /// <para>
        /// Text is resolved to <paramref name="language"/> exactly as in <see cref="GetActive"/>.
        /// </para>
        /// </summary>
        Task<IReadOnlyList<AnnouncementHistoryItemDto>> GetHistory(
            IReadOnlyCollection<AnnouncementAudience> audiences, string userId, DateTime nowUtc,
            DateTime? afterPublishFromUtc, Guid? afterId, int take,
            string language, string defaultLanguage, CancellationToken ct = default);

        /// <summary>
        /// Record that <paramref name="userId"/> dismissed <paramref name="announcementId"/>. IDEMPOTENT:
        /// a repeat is a no-op that still reports success, never a conflict. Returns FALSE only when the
        /// announcement does not exist.
        /// </summary>
        Task<bool> Dismiss(Guid announcementId, string userId, DateTime dismissedAtUtc, CancellationToken ct = default);

        /// <summary>The row, or NULL when there is none. Full shape — admin/service use only.</summary>
        Task<AnnouncementDto?> GetById(Guid id, CancellationToken ct = default);

        /// <summary>Every announcement, newest publish date first. The admin CRUD list.</summary>
        Task<IReadOnlyList<AnnouncementDto>> GetAll(CancellationToken ct = default);

        /// <summary>
        /// Insert an admin-authored announcement and return the persisted row. The caller supplies the
        /// server-owned fields it is allowed to set (Source, CreatedAtUtc, CreatedByUserId) on the DTO.
        /// </summary>
        Task<AnnouncementDto> Add(AnnouncementDto announcement, CancellationToken ct = default);

        /// <summary>
        /// Overwrite the editable fields of an existing row. Returns FALSE when the row is gone.
        /// Source and CreatedAtUtc are never touched here — provenance survives an edit, which is what
        /// keeps the slug-immutability rule enforceable on a seeded row.
        /// </summary>
        Task<bool> Update(AnnouncementDto announcement, CancellationToken ct = default);

        /// <summary>
        /// Delete the row (its dismissals cascade). Returns FALSE when it was already gone. The seed log
        /// is deliberately NOT touched: that is what stops a restart resurrecting a deleted seeded row.
        /// </summary>
        Task<bool> Delete(Guid id, CancellationToken ct = default);

        /// <summary>TRUE when some OTHER row already uses <paramref name="slug"/>.</summary>
        Task<bool> SlugTakenByAnother(string slug, Guid exceptId, CancellationToken ct = default);
    }
}
