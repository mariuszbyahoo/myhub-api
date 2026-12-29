using MyHub.VideoHosting.DTOs.Announcements;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// Why a write to /api/admin/announcements did not go through. Presence validation (a blank title or
    /// body) is NOT in here — the controller answers that with its own 400 before the service is called,
    /// so these values are only the ones that need a DB look-up to establish.
    /// </summary>
    public enum AnnouncementWriteOutcome
    {
        Ok = 0,

        /// <summary>No announcement with that id.</summary>
        NotFound = 1,

        /// <summary>
        /// The edit tried to change the Slug of a row the startup seeder owns. Renaming it would make the
        /// next container restart re-insert the announcement under the slug still recorded in
        /// AnnouncementSeedLog — see <see cref="AnnouncementSource"/>.
        /// </summary>
        SlugImmutable = 2,

        /// <summary>Another announcement already uses that slug (the unique index would reject it).</summary>
        SlugTaken = 3
    }

    /// <summary>Outcome plus the persisted row, so a caller does not have to re-read after a write.</summary>
    public class AnnouncementWriteResult
    {
        public AnnouncementWriteOutcome Outcome { get; set; }

        /// <summary>The persisted row on <see cref="AnnouncementWriteOutcome.Ok"/>; NULL otherwise.</summary>
        public AnnouncementDto? Announcement { get; set; }
    }

    /// <summary>
    /// "MyHub news": the read/dismiss surface for a logged-in reader and the admin CRUD behind it.
    ///
    /// <para>
    /// This is the one place the AUDIENCE rule is decided. Both the read path and the dismiss path resolve
    /// the caller's audiences through the same method, which is what guarantees a user cannot dismiss an
    /// announcement they were never allowed to read — that gap is the usual way an audience filter turns
    /// into a leak, since dismiss handlers tend to be written as "just an upsert".
    /// </para>
    /// </summary>
    public interface IAnnouncementService
    {
        /// <summary>
        /// The announcements this user should see now, ordered Severity DESC then PublishFromUtc DESC,
        /// with the ones they have dismissed removed. An empty list is the normal case.
        ///
        /// <para>
        /// <paramref name="language"/> is what the CALLER asked for and is never trusted blindly: an
        /// absent or unsupported value resolves to the instance's DefaultLanguage rather than being
        /// refused, and a notice with no text in the chosen language falls back rather than 404ing. That
        /// deliberately differs from the public Section Engine pages — an announcement popup is transient
        /// and authenticated, with no SEO or duplicate-content exposure, and an English notice beats an
        /// empty modal.
        /// </para>
        /// </summary>
        Task<IReadOnlyList<ActiveAnnouncementDto>> GetActiveAsync(string userId, string? language = null, CancellationToken ct = default);

        /// <summary>
        /// Everything ever published to this user, newest first, expiry IRRELEVANT — including the rows
        /// they have dismissed, each carrying when they dismissed it. This is "what have I been sent?";
        /// <see cref="GetActiveAsync"/> is "what should pop up?", and the two must not be conflated.
        ///
        /// <para>
        /// <paramref name="take"/> is CLAMPED, never rejected: at most 100, and anything absent or
        /// non-positive means the default 50. <paramref name="cursor"/> is an opaque
        /// <see cref="AnnouncementHistoryCursor"/> from a previous page — the caller is expected to have
        /// validated it, and an undecodable one is treated here as no cursor at all.
        /// </para>
        /// <para>
        /// <paramref name="language"/> behaves exactly as in <see cref="GetActiveAsync"/>.
        /// </para>
        /// </summary>
        Task<AnnouncementHistoryPage> GetHistoryAsync(string userId, int? take, string? cursor, string? language = null, CancellationToken ct = default);

        /// <summary>
        /// Mark an announcement dismissed for this user. IDEMPOTENT — a repeat succeeds rather than
        /// conflicting. FALSE when the announcement does not exist OR is not addressed to this caller's
        /// audience; the two are deliberately indistinguishable, so an id cannot be probed for existence.
        /// </summary>
        Task<bool> DismissAsync(Guid announcementId, string userId, CancellationToken ct = default);

        /// <summary>Admin: every announcement, newest first.</summary>
        Task<IReadOnlyList<AnnouncementDto>> GetAllAsync(CancellationToken ct = default);

        /// <summary>Admin: the row by id, or NULL.</summary>
        Task<AnnouncementDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

        /// <summary>
        /// Admin: create an announcement. Source is forced to
        /// <see cref="AnnouncementSource.Admin"/> and CreatedByUserId to <paramref name="adminUserId"/> —
        /// neither is client-supplied.
        /// </summary>
        Task<AnnouncementWriteResult> CreateAsync(UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default);

        /// <summary>
        /// Admin: overwrite an announcement's editable fields. A seeded row IS editable; only its Slug is
        /// frozen. Source is preserved (an edit does not launder a seeded row into an admin row) while
        /// CreatedByUserId is stamped with the editing admin — the row's "who last touched this".
        /// </summary>
        Task<AnnouncementWriteResult> UpdateAsync(Guid id, UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default);

        /// <summary>
        /// Admin: delete an announcement, seeded or not. FALSE when it was already gone. The seed log
        /// entry SURVIVES on purpose, so a restart does not bring a deleted seeded announcement back.
        /// </summary>
        Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

        /// <summary>
        /// The audiences <paramref name="userId"/> belongs to. Exposed on the interface because it is the
        /// contract both read and dismiss share, and because it is the part worth asserting directly in
        /// tests rather than only through two endpoints.
        /// </summary>
        Task<IReadOnlyCollection<AnnouncementAudience>> ResolveAudiencesAsync(string userId, CancellationToken ct = default);
    }
}
