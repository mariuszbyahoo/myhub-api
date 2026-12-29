using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This <c>.changes</c> slug has already been seeded on this instance." The seeder's idempotency key,
    /// and the reason it is a SEPARATE table rather than an EXISTS check against Announcements.
    ///
    /// <para>
    /// Keying on this table instead of on the announcement row is deliberate and is the whole point:
    /// if an admin DELETES a seeded announcement, the log row survives, so the next container restart
    /// does NOT resurrect it. Keyed on Announcements it would come back on every deploy — an
    /// announcement the owner explicitly dismissed-forever reappearing is the failure this table exists
    /// to prevent. (AnnouncementSeederTests pins exactly that.)
    /// </para>
    /// <para>
    /// Slug is the PRIMARY KEY, so a concurrent double-seed — two containers booting at once during a
    /// rolling deploy — loses at the DB rather than inserting the announcement twice.
    /// </para>
    /// </summary>
    public class AnnouncementSeedLog
    {
        /// <summary>The front-matter <c>slug</c> of the <c>.changes</c> file. Primary key.</summary>
        public string Slug { get; set; } = string.Empty;

        public DateTime SeededAtUtc { get; set; }
    }
}
