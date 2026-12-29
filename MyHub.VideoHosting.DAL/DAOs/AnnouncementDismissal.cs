using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This user has seen this announcement." A COMPOSITE primary key on
    /// (<see cref="AnnouncementId"/>, <see cref="UserId"/>) is what makes POST /dismiss idempotent at the
    /// DB level rather than by an app-level check-then-insert: a second dismiss is a no-op because the row
    /// already exists, so a double-click or a retried request can never 409 or duplicate.
    ///
    /// <para>
    /// Cascades from the announcement — deleting an announcement takes its dismissals with it, since a
    /// dismissal of a row that no longer exists means nothing. There is deliberately NO cascade from
    /// MyHubUser (no FK to AspNetUsers at all): the same choice as InstanceSecret.UpdatedByUserId, and it
    /// keeps this table off the account-deletion path. A stale row for a deleted user is inert — it can
    /// only ever hide an announcement from an id that can no longer log in.
    /// </para>
    /// </summary>
    public class AnnouncementDismissal
    {
        public Guid AnnouncementId { get; set; }

        /// <summary>
        /// ASP.NET Identity user id, stored LOWERCASE. The JWT <c>nameid</c> claim is upper-cased by
        /// JwtGenerator while AspNetUsers.Id is lowercase, and this column is compared for equality on
        /// every /active read — so writers normalise on the way in rather than every reader remembering
        /// to. Mirrors EntitlementRepository, which lowercases both sides for exactly this reason.
        /// </summary>
        public string UserId { get; set; } = string.Empty;

        public DateTime DismissedAtUtc { get; set; }
    }
}
