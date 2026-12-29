using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <summary>
    /// Bilingual announcements: <c>Announcements.Title</c> and <c>Announcements.BodyMarkdown</c> stop being
    /// <c>text</c> and become <c>jsonb</c> holding a LocalizedText — a language code → value map.
    ///
    /// <para>
    /// THIS ONE IS NOT ADDITIVE, unlike <c>AddAnnouncements</c>, and the difference matters because
    /// migrations auto-apply at container start while the PREVIOUS build may still be serving. Two
    /// <c>ALTER COLUMN … TYPE</c> statements rewrite the Announcements table and hold an ACCESS EXCLUSIVE
    /// lock on it for the duration. That is acceptable HERE and only here: the table holds a handful of
    /// rows (an instance publishes a few notices a year), nothing on the login or playback path reads it,
    /// and the worst case for a reader mid-deploy is one poll of /api/announcements/active failing — which
    /// the popup already treats as "no news". Do not copy this shape onto a table with real row counts.
    /// </para>
    /// <para>
    /// NOTHING IS MACHINE-TRANSLATED. Each existing value is wrapped verbatim as the language it was
    /// authored in — <c>'Planned downtime'</c> becomes <c>{"en": "Planned downtime"}</c> — and every other
    /// configured language stays ABSENT. Not an empty string: a blank would satisfy a naive presence check
    /// forever and quietly mark the row as translated. A Polish reader gets the English text through
    /// LocalizedText's fallback until a human translates the notice in the admin panel.
    /// </para>
    /// <para>
    /// IDEMPOTENT BY SHAPE, not merely by the migration-history table. Each statement is a no-op if the
    /// column is already <c>jsonb</c>, and the USING clause additionally re-checks each VALUE (object vs
    /// scalar), so a half-converted table — a hand-run ALTER, an interrupted deploy — converges instead of
    /// double-wrapping into <c>{"en": "{\"en\": …}"}</c>.
    /// </para>
    /// <para>
    /// The DOWN direction is DELIBERATELY LOSSY and cannot be otherwise: a text column holds one language,
    /// so reverting keeps the default one and DISCARDS every translation. Reverting after Polish has been
    /// authored throws that work away. It is written for a rollback minutes after a bad deploy, not as a
    /// routine escape hatch.
    /// </para>
    /// </summary>
    public partial class LocalizeAnnouncementText : Migration
    {
        /// <summary>
        /// The language existing single-language rows are wrapped as. Hardcoded rather than read from the
        /// MyHubSettings jsonb singleton, and that is correct rather than lazy: <c>DefaultLanguage</c> is
        /// introduced by THIS ticket, so no instance can have set it before this migration runs, and every
        /// row predating it was authored in English regardless of what the operator later prefers.
        /// Matches <c>LanguagePolicy.FallbackLanguage</c>.
        /// </summary>
        public const string LegacyLanguage = "en";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ToLocalizedJsonb("Announcements", "Title", LegacyLanguage));
            migrationBuilder.Sql(ToLocalizedJsonb("Announcements", "BodyMarkdown", LegacyLanguage));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ToPlainText("Announcements", "Title", LegacyLanguage));
            migrationBuilder.Sql(ToPlainText("Announcements", "BodyMarkdown", LegacyLanguage));
        }

        /// <summary>
        /// Convert a <c>text</c> column to <c>jsonb</c>, wrapping each existing value as
        /// <paramref name="language"/> and leaving an already-converted value alone.
        ///
        /// <para>
        /// Exposed (rather than inlined) so the migration test can run the EXACT statement this migration
        /// runs against a scratch table on a real Postgres, instead of asserting against a second copy of
        /// the SQL that would be free to drift from this one.
        /// </para>
        /// <para>
        /// The identifiers are interpolated into a <c>format(…%I…)</c> call, which quotes them properly.
        /// Every argument is a compile-time literal from this file — there is no caller-supplied input on
        /// this path — but going through <c>format</c> keeps that true if one is ever added.
        /// </para>
        /// <para>
        /// <c>IS JSON OBJECT</c> is the PostgreSQL 16 predicate (the version this product deploys — see
        /// deploy/docker-compose.yml). It is what makes the conversion value-wise idempotent: a value that
        /// is already an object is cast, anything else — including a JSON scalar such as a quoted string —
        /// is wrapped. A NULL is neither, so it takes the ELSE branch and becomes <c>{"en": null}</c>,
        /// which the application reads as an absent translation.
        /// </para>
        /// </summary>
        public static string ToLocalizedJsonb(string table, string column, string language) => $"""
            DO $do$
            DECLARE
                column_type text;
            BEGIN
                SELECT data_type INTO column_type
                FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = '{table}'
                  AND column_name = '{column}';

                -- No such column (a database this migration does not apply to), or the work is already
                -- done. Either way: nothing to do, and re-running must stay a no-op.
                IF column_type IS NULL OR column_type = 'jsonb' THEN
                    RETURN;
                END IF;

                EXECUTE format(
                    'ALTER TABLE %I ALTER COLUMN %I TYPE jsonb USING '
                    'CASE WHEN %I IS JSON OBJECT THEN %I::jsonb '
                    'ELSE jsonb_build_object(%L, %I) END',
                    '{table}', '{column}', '{column}', '{column}', '{language}', '{column}');
            END
            $do$;
            """;

        /// <summary>
        /// The reverse: <c>jsonb</c> back to <c>text</c>, keeping <paramref name="language"/> and DROPPING
        /// every other translation. A row with no text in that language reverts to the empty string rather
        /// than NULL, because the column is NOT NULL.
        /// </summary>
        public static string ToPlainText(string table, string column, string language) => $"""
            DO $do$
            DECLARE
                column_type text;
            BEGIN
                SELECT data_type INTO column_type
                FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = '{table}'
                  AND column_name = '{column}';

                IF column_type IS DISTINCT FROM 'jsonb' THEN
                    RETURN;
                END IF;

                EXECUTE format(
                    'ALTER TABLE %I ALTER COLUMN %I TYPE text USING COALESCE(%I ->> %L, '''')',
                    '{table}', '{column}', '{column}', '{language}');
            END
            $do$;
            """;
    }
}
