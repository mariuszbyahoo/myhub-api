using MyHub.VideoHosting.DTOs.Localization;
using System.Collections.Generic;
using System.Linq;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>One (field, language) pair that an admin write left empty.</summary>
    public class MissingTranslation
    {
        /// <summary>The request field, spelled as it appears ON THE WIRE (camelCase) — <c>title</c> or
        /// <c>bodyMarkdown</c> — so the panel can key straight off it instead of mapping C# names.</summary>
        public string Field { get; set; } = string.Empty;

        /// <summary>The lowercase ISO 639-1 code that has no text.</summary>
        public string Language { get; set; } = string.Empty;
    }

    /// <summary>
    /// The 400 body for <see cref="AnnouncementTranslationPolicy.IncompleteCode"/>: the usual machine-
    /// readable <c>code</c>, plus WHICH pairs are empty, so the admin SPA can render a per-field list
    /// ("Polish title missing") rather than one generic error next to a form with four text boxes.
    /// </summary>
    public class IncompleteTranslationError
    {
        /// <summary>Always <see cref="AnnouncementTranslationPolicy.IncompleteCode"/>. Named <c>code</c> on
        /// the wire, the same convention every other refusal on the admin controllers uses.</summary>
        public string Code { get; set; } = AnnouncementTranslationPolicy.IncompleteCode;

        /// <summary>Every empty (field, language) pair, ordered field-then-language so two identical
        /// refusals read identically.</summary>
        public IReadOnlyList<MissingTranslation> Missing { get; set; } = new List<MissingTranslation>();
    }

    /// <summary>
    /// "An announcement cannot be saved with a language missing" — the rule, in one place, as pure
    /// functions over the request and the configured language list. Same shape as WebAnalyticsPolicy and
    /// CoolingOffPolicy: the controller and the tests read this rather than each spelling the rule out.
    ///
    /// <para>
    /// This is the signed-off decision from design-bilingual-pages §8.1 and it is deliberately STRICTER
    /// than the read path, which falls back rather than failing. Authoring is a moment with a human in
    /// front of it who can be told what is missing; a reader's popup at 3am is not.
    /// </para>
    /// </summary>
    public static class AnnouncementTranslationPolicy
    {
        /// <summary>
        /// Machine-readable 400 code for a write that left a configured language empty. The admin SPA
        /// surfaces <c>body.code</c>, so this string is a CONTRACT — the same convention as
        /// <c>slug-taken</c>/<c>title-too-long</c> on AdminAnnouncementsController.
        /// </summary>
        public const string IncompleteCode = "announcement-translation-incomplete";

        /// <summary>The wire name of the title field, as it appears in <see cref="MissingTranslation.Field"/>.</summary>
        public const string TitleField = "title";

        /// <summary>The wire name of the body field.</summary>
        public const string BodyField = "bodyMarkdown";

        /// <summary>
        /// Every (field, language) pair that <paramref name="request"/> leaves empty, or an EMPTY list when
        /// the write is complete.
        ///
        /// <para>
        /// A field that is entirely absent is NOT reported here — the controller answers that with the
        /// pre-existing <c>title-required</c>/<c>body-markdown-required</c> codes, which the panel already
        /// renders, and which say something more useful than "all languages are missing". This method is
        /// specifically about the partly-translated case the bilingual work introduces.
        /// </para>
        /// </summary>
        public static IReadOnlyList<MissingTranslation> FindMissing(
            UpsertAnnouncementRequest? request, IReadOnlyList<string> languages)
        {
            var missing = new List<MissingTranslation>();
            if (request == null || languages == null || languages.Count == 0) return missing;

            Collect(TitleField, request.Title, languages, missing);
            Collect(BodyField, request.BodyMarkdown, languages, missing);
            return missing;
        }

        private static void Collect(
            string field, LocalizedText? value, IReadOnlyList<string> languages, List<MissingTranslation> into)
        {
            // Nothing authored at all in this field -> the caller's own required-field check owns it.
            if (value == null || value.IsEmpty) return;
            foreach (var language in languages.Where(l => !value.Has(l)))
                into.Add(new MissingTranslation { Field = field, Language = language });
        }
    }
}
