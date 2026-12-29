using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// A user's report of a <see cref="Comment"/>. One row per (reporter, comment) — a unique index makes
    /// re-reporting a no-op rather than an inflated count, so the admin queue reflects how many DISTINCT
    /// people complained.
    ///
    /// <para>Dismissal is recorded, not deleted (<see cref="DismissedAt"/>): a dismissed report stays as
    /// evidence and, because the unique index still holds, stops the same user re-raising it. Deleting the
    /// commented-on comment cascades these away.</para>
    /// </summary>
    public class CommentReport
    {
        public Guid Id { get; set; }

        /// <summary>The reported comment. FK to Comments, cascade delete.</summary>
        public Guid CommentId { get; set; }

        /// <summary>ASP.NET Identity user id of the reporter.</summary>
        public string ReporterUserId { get; set; } = string.Empty;

        /// <summary>Optional free-text reason supplied by the reporter (length-capped by the controller).</summary>
        public string? Reason { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>NULL = still open/pending in the admin queue. Set when an admin dismisses it.</summary>
        public DateTimeOffset? DismissedAt { get; set; }

        /// <summary>Which admin dismissed it (audit trail); NULL while open.</summary>
        public string? DismissedByUserId { get; set; }
    }
}
