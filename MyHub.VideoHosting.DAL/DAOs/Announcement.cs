using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// One "MyHub news" item: a platform release note or a maintenance window, shown to the audience it
    /// is addressed to until it expires or the reader dismisses it.
    ///
    /// <para>
    /// Rows arrive one of two ways — the startup seeder reading <c>.changes/*.md</c> out of the image
    /// (<see cref="AnnouncementSource.Seeded"/>), or an admin through /api/admin/announcements
    /// (<see cref="AnnouncementSource.Admin"/>). Both live in this one table; nothing downstream branches
    /// on the source except the slug-immutability rule.
    /// </para>
    /// <para>
    /// Every column is nullable or has a store default, and the whole entity is a NEW table, so the
    /// migration is safe to apply automatically at container start while the previous build is still
    /// serving requests.
    /// </para>
    /// </summary>
    public class Announcement
    {
        public Guid Id { get; set; }

        /// <summary>
        /// Stable key, UNIQUE when set (a partial index — NULLs do not collide in Postgres anyway, and the
        /// filter makes that explicit). For a seeded row this is the front-matter <c>slug</c> and the value
        /// AnnouncementSeedLog is keyed on. NULL for admin-authored rows, which need no such key.
        /// </summary>
        public string? Slug { get; set; }

        public AnnouncementKind Kind { get; set; }

        /// <summary>
        /// The headline in every language the instance publishes, stored as a single jsonb column
        /// (<c>{"en":"…","pl":"…"}</c>). Reader endpoints resolve ONE language out of this before it
        /// reaches the SPA; the admin CRUD surface returns the whole map so the editor can show both.
        /// </summary>
        public LocalizedText Title { get; set; } = new();

        /// <summary>
        /// Markdown source, per language. Stored and served verbatim; rendering happens in the SPA.
        /// </summary>
        public LocalizedText BodyMarkdown { get; set; } = new();

        /// <summary>
        /// Visible from. Set to "now" by the seeder, so a release note appears on the boot that ships it
        /// rather than being backdated to whenever the markdown was written.
        /// </summary>
        public DateTime PublishFromUtc { get; set; }

        /// <summary>Visible until. NULL = never expires (maintenance notices usually set it).</summary>
        public DateTime? ExpiresUtc { get; set; }

        /// <summary>Maintenance window start. Informational only — nothing schedules off it.</summary>
        public DateTime? WindowStartUtc { get; set; }

        /// <summary>Maintenance window end. Informational only — nothing schedules off it.</summary>
        public DateTime? WindowEndUtc { get; set; }

        /// <summary>
        /// WHO may see it, enforced server-side on read and on dismiss. Store default is
        /// AdminOnly (ordinal 2): the narrowest audience, so a row written by anything that bypassed the
        /// application cannot broadcast itself to viewers.
        /// </summary>
        public AnnouncementAudience Audience { get; set; }

        public AnnouncementSeverity Severity { get; set; }
        public AnnouncementSource Source { get; set; }
        public DateTime CreatedAtUtc { get; set; }

        /// <summary>
        /// The admin who last wrote this row through the CRUD surface; NULL for an untouched seeded row.
        /// Audit only, and deliberately NOT a foreign key to MyHubUser — the same reasoning as
        /// InstanceSecret.UpdatedByUserId: a cascade would delete the instance's announcements along with
        /// whichever admin account happened to write them.
        /// </summary>
        public string? CreatedByUserId { get; set; }
    }
}
