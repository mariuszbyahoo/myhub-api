using MyHub.VideoHosting.DTOs.Localization;
using System;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// Admin create/update body for /api/admin/announcements. Its own type rather than reusing
    /// <see cref="AnnouncementDto"/>: the four server-owned fields (Id, Source, CreatedAtUtc,
    /// CreatedByUserId) are absent here, so a client cannot even attempt to set them and there is no
    /// hand-written "ignore these on write" step to forget.
    ///
    /// <para>
    /// No [Required] attributes on purpose — automatic model validation would answer a blank title with a
    /// ProblemDetails page, while the admin panel switches on the machine-readable
    /// <c>{ code: "..." }</c> shapes the controller returns (the same convention as
    /// AdminModerationController.SetApiKey).
    /// </para>
    /// </summary>
    public class UpsertAnnouncementRequest
    {
        /// <summary>
        /// Optional stable key. Blank/absent means "no slug", which is the normal case for an
        /// admin-authored notice. Immutable on a row the startup seeder owns — see
        /// <see cref="AnnouncementSource.Seeded"/>.
        /// </summary>
        public string? Slug { get; set; }

        public AnnouncementKind Kind { get; set; } = AnnouncementKind.Release;

        /// <summary>
        /// The headline in EVERY configured language — <c>{"en":"…","pl":"…"}</c>. A map with a language
        /// missing or blank is refused with <see cref="AnnouncementTranslationPolicy.IncompleteCode"/>;
        /// there is no "save the English now, translate later" path, by the signed-off decision in
        /// design-bilingual-pages §8.1.
        /// </summary>
        public LocalizedText? Title { get; set; }

        /// <summary>Markdown source in every configured language. Same completeness rule as <see cref="Title"/>.</summary>
        public LocalizedText? BodyMarkdown { get; set; }

        /// <summary>NULL on create means "publish now".</summary>
        public DateTime? PublishFromUtc { get; set; }

        public DateTime? ExpiresUtc { get; set; }
        public DateTime? WindowStartUtc { get; set; }
        public DateTime? WindowEndUtc { get; set; }

        /// <summary>
        /// Defaults to <see cref="AnnouncementAudience.AdminOnly"/> — the narrowest audience, so an
        /// omitted key can never widen distribution beyond the instance owner.
        /// </summary>
        public AnnouncementAudience Audience { get; set; } = AnnouncementAudience.AdminOnly;

        public AnnouncementSeverity Severity { get; set; } = AnnouncementSeverity.Info;
    }
}
