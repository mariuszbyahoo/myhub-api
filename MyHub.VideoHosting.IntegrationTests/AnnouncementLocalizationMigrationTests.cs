using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// The <c>LocalizeAnnouncementText</c> data conversion, on a REAL PostgreSQL 16 — the only place it can
    /// be asserted, because every interesting part of it (<c>ALTER COLUMN … TYPE jsonb USING</c>, the
    /// <c>IS JSON OBJECT</c> shape test, <c>jsonb_build_object</c>) is server-side SQL that no in-memory
    /// provider models.
    ///
    /// <para>
    /// It runs the statements against a SCRATCH TABLE rather than against Announcements itself. The fixture
    /// boots the real host, which has already migrated the schema forward, so the production table is
    /// jsonb before any test gets a look at it — unwinding that to re-run the conversion would mean
    /// migrating the shared database backwards underneath every other test in the "app" collection. The
    /// scratch table is shaped like the pre-migration one, and the SQL under test is fetched from the
    /// migration class itself (<see cref="LocalizeAnnouncementText.ToLocalizedJsonb"/>) rather than
    /// retyped here, so this cannot pass against a second copy that has drifted from the one that ships.
    /// </para>
    /// <para>
    /// Not run by the PR gate (that workflow runs the unit suite only — this project needs Docker for
    /// Testcontainers), but it runs locally and on any box with a daemon, and it is the only coverage that
    /// would catch the conversion SQL being invalid Postgres before a container start applies it for real.
    /// </para>
    /// </summary>
    [Collection("app")]
    public class AnnouncementLocalizationMigrationTests
    {
        private readonly AppFixture _app;

        public AnnouncementLocalizationMigrationTests(AppFixture app) => _app = app;

        private const string Scratch = "LocalizeMigrationScratch";

        [Fact]
        public async Task A_legacy_string_becomes_an_English_object_and_leaves_Polish_ABSENT()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await CreateLegacyTable(db);
            await Insert(db, "Planned downtime");

            await db.Database.ExecuteSqlRawAsync(
                LocalizeAnnouncementText.ToLocalizedJsonb(Scratch, "Title", "en"));

            Assert.Equal("jsonb", await ColumnType(db));
            Assert.Equal("Planned downtime", await Scalar(db, $"SELECT \"Title\" ->> 'en' FROM \"{Scratch}\""));
            // NOT an empty string. A blank would satisfy every later presence check and silently mark the
            // row as translated — the whole point of "never invent a translation".
            Assert.Null(await Scalar(db, $"SELECT \"Title\" ->> 'pl' FROM \"{Scratch}\""));
            // jsonb_exists rather than the `?` operator: `?` is also an ADO parameter placeholder, and
            // which one wins depends on the driver — not something an assertion should rest on.
            Assert.Equal("false", await Scalar(db, $"SELECT jsonb_exists(\"Title\", 'pl')::text FROM \"{Scratch}\""));

            await Drop(db);
        }

        [Fact]
        public async Task Running_it_TWICE_is_a_no_op()
        {
            // The guard that matters for a rolling deploy or a hand-run ALTER: a second pass must not
            // double-wrap into {"en": "{\"en\": …}"}.
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await CreateLegacyTable(db);
            await Insert(db, "Planned downtime");

            var sql = LocalizeAnnouncementText.ToLocalizedJsonb(Scratch, "Title", "en");
            await db.Database.ExecuteSqlRawAsync(sql);
            var afterFirst = await Scalar(db, $"SELECT \"Title\"::text FROM \"{Scratch}\"");
            await db.Database.ExecuteSqlRawAsync(sql);
            var afterSecond = await Scalar(db, $"SELECT \"Title\"::text FROM \"{Scratch}\"");

            Assert.Equal(afterFirst, afterSecond);
            Assert.Equal("Planned downtime", await Scalar(db, $"SELECT \"Title\" ->> 'en' FROM \"{Scratch}\""));

            await Drop(db);
        }

        [Fact]
        public async Task An_already_converted_value_is_preserved_rather_than_wrapped_again()
        {
            // Value-wise idempotency, independent of the column-type guard: a half-converted table — one
            // interrupted deploy, one hand-run statement — must converge rather than corrupt.
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await CreateLegacyTable(db);
            await Insert(db, """{"en": "Already done", "pl": "Już zrobione"}""");
            await Insert(db, "Still plain");

            await db.Database.ExecuteSqlRawAsync(
                LocalizeAnnouncementText.ToLocalizedJsonb(Scratch, "Title", "en"));

            Assert.Equal("Już zrobione",
                await Scalar(db, $"SELECT \"Title\" ->> 'pl' FROM \"{Scratch}\" WHERE jsonb_exists(\"Title\", 'pl')"));
            Assert.Equal("Still plain",
                await Scalar(db, $"SELECT \"Title\" ->> 'en' FROM \"{Scratch}\" WHERE NOT jsonb_exists(\"Title\", 'pl')"));

            await Drop(db);
        }

        [Fact]
        public async Task The_down_direction_keeps_the_default_language_and_drops_the_rest()
        {
            // Lossy BY CONSTRUCTION — a text column holds one language. Pinned so the loss is a documented
            // property of the rollback rather than a surprise the first time someone runs it.
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await CreateLegacyTable(db);
            await Insert(db, "Planned downtime");

            await db.Database.ExecuteSqlRawAsync(LocalizeAnnouncementText.ToLocalizedJsonb(Scratch, "Title", "en"));
            // ExecuteSqlRawAsync runs the SQL through string.Format (for {0}-style parameters), so a
            // literal JSON brace must be escaped TWICE: once for the C# interpolation, once for EF.
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE \"{Scratch}\" SET \"Title\" = \"Title\" || '{{{{\"pl\": \"Planowana przerwa\"}}}}'::jsonb");
            await db.Database.ExecuteSqlRawAsync(LocalizeAnnouncementText.ToPlainText(Scratch, "Title", "en"));

            Assert.Equal("text", await ColumnType(db));
            Assert.Equal("Planned downtime", await Scalar(db, $"SELECT \"Title\" FROM \"{Scratch}\""));

            await Drop(db);
        }

        [Fact]
        public async Task A_column_that_does_not_exist_is_skipped_silently()
        {
            // The statement must be safe to run against a database this migration does not describe —
            // otherwise a partially-migrated instance fails the container start, which is the one thing
            // the announcements feature is not allowed to do.
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            await db.Database.ExecuteSqlRawAsync(
                LocalizeAnnouncementText.ToLocalizedJsonb("NoSuchTable", "NoSuchColumn", "en"));
        }

        // ── scratch-table plumbing ───────────────────────────────────────────────────

        /// <summary>The Announcements text column as it looked before this migration: NOT NULL text.</summary>
        private static async Task CreateLegacyTable(AppDbContext db)
        {
            await Drop(db);
            await db.Database.ExecuteSqlRawAsync(
                $"CREATE TABLE \"{Scratch}\" (\"Id\" uuid PRIMARY KEY, \"Title\" text NOT NULL)");
        }

        private static Task Drop(AppDbContext db)
            => db.Database.ExecuteSqlRawAsync($"DROP TABLE IF EXISTS \"{Scratch}\"");

        private static Task Insert(AppDbContext db, string title)
            => db.Database.ExecuteSqlRawAsync(
                $"INSERT INTO \"{Scratch}\" (\"Id\", \"Title\") VALUES ({{0}}, {{1}})", Guid.NewGuid(), title);

        /// <summary>
        /// One scalar, read through a plain ADO command rather than EF's SqlQueryRaw — that helper insists
        /// the projected column be named <c>Value</c>, which would mean aliasing every assertion below and
        /// obscuring what each one actually reads.
        /// </summary>
        private static async Task<string?> Scalar(AppDbContext db, string sql)
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? null : value.ToString();
        }

        private static Task<string?> ColumnType(AppDbContext db)
            => Scalar(db,
                "SELECT data_type FROM information_schema.columns "
                + $"WHERE table_schema = current_schema() AND table_name = '{Scratch}' AND column_name = 'Title'");
    }
}
