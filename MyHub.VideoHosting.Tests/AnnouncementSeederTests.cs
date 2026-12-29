using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Announcements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The startup seeder that turns <c>.changes/*.md</c> into announcements
    /// (<see cref="AnnouncementSeeder"/>), and the front-matter parser under it.
    ///
    /// <para>
    /// Grouped as the ticket asks: the normal path, the seeding/idempotency invariants, and the edge cases.
    /// The seeder takes its clock and its directory as arguments precisely so a "boot" is a plain method
    /// call here — there is no host, no Postgres and no container involved.
    /// </para>
    /// <para>
    /// InMemory rather than a relational provider is fine for what these tests assert: the seeder writes
    /// through EF's change tracker and the invariants are about WHICH rows exist after N boots, not about
    /// SQL. The one relational behaviour that matters — a single SaveChanges being one transaction — is a
    /// provider guarantee, not something a test double could demonstrate anyway.
    /// </para>
    /// </summary>
    public class AnnouncementSeederTests : IDisposable
    {
        private readonly string _dir;
        private readonly ILogger _logger = NullLogger.Instance;

        public AnnouncementSeederTests()
        {
            // A fresh directory per test class instance (xUnit constructs one per test), so files written
            // by one case can never be seen by another.
            _dir = Path.Combine(Path.GetTempPath(), "myhub-changes-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* a leftover temp dir is not a failure */ }
        }

        // ── normal path ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task First_boot_inserts_the_announcement_and_logs_the_slug()
        {
            Write("2026-08-release.md", """
                ---
                slug: 2026-08-release
                kind: Release
                audience: AdminOnly
                severity: Info
                expiresAfterDays: 14
                title: Cooling-off, BYO OpenAI key, faster API
                ---

                Some **markdown** prose for the instance owner.
                """);
            var bootAt = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
            using var db = NewDb();

            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, bootAt);

            Assert.Equal(1, inserted);
            var announcement = await db.Announcements.SingleAsync();
            Assert.Equal("2026-08-release", announcement.Slug);
            // The NEW SHAPE: the file's prose under the language it was authored in, and NOTHING under
            // any other — the seeder must never invent a translation.
            Assert.Equal("Cooling-off, BYO OpenAI key, faster API", announcement.Title["en"]);
            Assert.Contains("**markdown**", announcement.BodyMarkdown["en"]!);
            Assert.False(announcement.Title.Has("pl"));
            Assert.False(announcement.BodyMarkdown.Has("pl"));
            Assert.Equal(AnnouncementKind.Release, announcement.Kind);
            Assert.Equal(AnnouncementAudience.AdminOnly, announcement.Audience);
            Assert.Equal(AnnouncementSeverity.Info, announcement.Severity);
            // Seeded, not Admin — the CRUD surface keys its slug-immutability rule off exactly this.
            Assert.Equal(AnnouncementSource.Seeded, announcement.Source);
            // Published as of THIS boot, and the expiry is computed from it, not from a date in the file.
            Assert.Equal(bootAt, announcement.PublishFromUtc);
            Assert.Equal(bootAt.AddDays(14), announcement.ExpiresUtc);
            // The log row is what makes the next boot a no-op.
            Assert.Equal("2026-08-release", (await db.AnnouncementSeedLog.SingleAsync()).Slug);
        }

        [Fact]
        public async Task An_omitted_expiry_never_expires()
        {
            Write("evergreen.md", """
                ---
                slug: evergreen
                title: Welcome to MyHub
                ---
                Body.
                """);
            using var db = NewDb();

            await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            Assert.Null((await db.Announcements.SingleAsync()).ExpiresUtc);
        }

        [Fact]
        public async Task Omitted_keys_fall_back_to_the_narrowest_audience()
        {
            // The default matters on its own: a release note that leaks to viewers is a worse failure than
            // one only the owner sees, so an author who forgets `audience:` must not broadcast.
            Write("minimal.md", """
                ---
                slug: minimal
                title: Minimal notice
                ---
                Body.
                """);
            using var db = NewDb();

            await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            var announcement = await db.Announcements.SingleAsync();
            Assert.Equal(AnnouncementAudience.AdminOnly, announcement.Audience);
            Assert.Equal(AnnouncementKind.Release, announcement.Kind);
            Assert.Equal(AnnouncementSeverity.Info, announcement.Severity);
        }

        [Fact]
        public async Task Every_file_in_the_directory_is_seeded()
        {
            Write("a.md", FileWith("slug-a", "A"));
            Write("b.md", FileWith("slug-b", "B"));
            Write("notes.txt", "not markdown, must be ignored");
            using var db = NewDb();

            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            Assert.Equal(2, inserted);
            Assert.Equal(new[] { "slug-a", "slug-b" },
                db.Announcements.Select(a => a.Slug).OrderBy(s => s).ToArray());
        }

        // ── seeding / idempotency ────────────────────────────────────────────────────

        [Fact]
        public async Task Second_boot_is_a_no_op()
        {
            Write("release.md", FileWith("release", "Release"));
            var db = NewDb();
            await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);
            var firstBootId = (await db.Announcements.SingleAsync()).Id;

            // A restart: a brand-new DbContext over the SAME store, exactly like a new container against
            // the same Postgres.
            db.Dispose();
            db = SameDb();
            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow.AddHours(1));

            Assert.Equal(0, inserted);
            var announcement = await db.Announcements.SingleAsync();
            // Not merely "still one row" — the SAME row, untouched. A delete-and-reinsert would lose every
            // dismissal (they cascade), silently re-showing the popup to everyone on every deploy.
            Assert.Equal(firstBootId, announcement.Id);
            Assert.Single(db.AnnouncementSeedLog);
            db.Dispose();
        }

        [Fact]
        public async Task A_seeded_announcement_an_admin_deleted_is_NOT_recreated_by_a_restart()
        {
            // THE invariant that dictated a separate AnnouncementSeedLog table. Idempotency is keyed on the
            // log, never on Announcements — so a notice the instance owner explicitly cleared stays
            // cleared, instead of coming back on the next deploy.
            Write("release.md", FileWith("release", "Release"));
            var db = NewDb();
            await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            // The admin deletes it through /api/admin/announcements (which never touches the seed log).
            db.Announcements.RemoveRange(db.Announcements);
            await db.SaveChangesAsync();
            db.Dispose();

            db = SameDb();
            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow.AddDays(1));

            Assert.Equal(0, inserted);
            Assert.Empty(db.Announcements);
            // The log row survived the delete — that is the whole mechanism.
            Assert.Single(db.AnnouncementSeedLog);
            db.Dispose();
        }

        [Fact]
        public async Task A_new_file_still_seeds_alongside_ones_already_seeded()
        {
            Write("first.md", FileWith("first", "First"));
            var db = NewDb();
            await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);
            db.Dispose();

            // The next release adds one file; the previous one must not be re-seeded.
            Write("second.md", FileWith("second", "Second"));
            db = SameDb();
            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            Assert.Equal(1, inserted);
            Assert.Equal(2, db.Announcements.Count());
            db.Dispose();
        }

        [Fact]
        public async Task Two_files_claiming_the_same_slug_seed_only_once()
        {
            Write("a-duplicate.md", FileWith("same-slug", "First one wins"));
            Write("b-duplicate.md", FileWith("same-slug", "Second one loses"));
            using var db = NewDb();

            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            Assert.Equal(1, inserted);
            // Deterministic (files are processed in ordinal filename order), so the loser is always the
            // same file rather than whatever the filesystem happened to enumerate second.
            Assert.Equal("First one wins", (await db.Announcements.SingleAsync()).Title["en"]);
        }

        // ── edge cases ───────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_malformed_file_is_skipped_and_the_good_ones_still_seed()
        {
            // The app must boot. A cosmetic content file is not allowed to be a second reason for an
            // instance to refuse to start — the migration gate is the only one.
            Write("a-broken.md", "no front matter at all, just prose");
            Write("b-broken.md", """
                ---
                slug: unterminated
                title: The fence is never closed
                """);
            Write("c-broken.md", """
                ---
                slug: bad-enum
                kind: Rumour
                title: Not a real kind
                ---
                Body.
                """);
            Write("d-good.md", FileWith("good", "This one is fine"));
            using var db = NewDb();

            var inserted = await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow);

            Assert.Equal(1, inserted);
            Assert.Equal("good", (await db.Announcements.SingleAsync()).Slug);
            // And nothing was logged as seeded for the files that failed, so fixing one and redeploying
            // still seeds it.
            Assert.Equal(new[] { "good" }, db.AnnouncementSeedLog.Select(l => l.Slug).ToArray());
        }

        [Fact]
        public async Task A_missing_directory_is_not_an_error()
        {
            using var db = NewDb();

            var inserted = await AnnouncementSeeder.SeedAsync(
                db, Path.Combine(_dir, "does-not-exist"), _logger, DateTime.UtcNow);

            Assert.Equal(0, inserted);
            Assert.Empty(db.Announcements);
        }

        [Fact]
        public async Task An_empty_directory_is_not_an_error()
        {
            using var db = NewDb();

            Assert.Equal(0, await AnnouncementSeeder.SeedAsync(db, _dir, _logger, DateTime.UtcNow));
        }

        // ── the front-matter parser ──────────────────────────────────────────────────

        [Fact]
        public void The_parser_reads_every_key()
        {
            var ok = ChangesFile.TryParse("""
                ---
                slug: 2026-09-maintenance
                kind: Maintenance
                audience: Everyone
                severity: Warning
                expiresAfterDays: 3
                title: Scheduled maintenance: Sunday 02:00-04:00 UTC
                ---

                We will be upgrading storage.
                """, out var file, out var error);

            Assert.True(ok, error);
            Assert.Equal("2026-09-maintenance", file!.Slug);
            Assert.Equal(AnnouncementKind.Maintenance, file.Kind);
            Assert.Equal(AnnouncementAudience.Everyone, file.Audience);
            Assert.Equal(AnnouncementSeverity.Warning, file.Severity);
            Assert.Equal(3, file.ExpiresAfterDays);
            // Split on the FIRST colon only — titles legitimately contain them.
            Assert.Equal("Scheduled maintenance: Sunday 02:00-04:00 UTC", file.Title);
            Assert.Equal("We will be upgrading storage.", file.BodyMarkdown);
        }

        [Fact]
        public void The_parser_accepts_keys_in_any_case_and_any_order()
        {
            var ok = ChangesFile.TryParse("""
                ---
                Title: Case insensitive
                SLUG: casing
                Audience: everyone
                ---
                Body.
                """, out var file, out var error);

            Assert.True(ok, error);
            Assert.Equal("casing", file!.Slug);
            Assert.Equal("Case insensitive", file.Title);
            Assert.Equal(AnnouncementAudience.Everyone, file.Audience);
        }

        [Fact]
        public void The_parser_ignores_an_unknown_key()
        {
            // Forward compatible on purpose: a file written for a later version of this format should still
            // seed on an older instance rather than silently vanishing from it.
            var ok = ChangesFile.TryParse("""
                ---
                slug: forward-compatible
                title: Has a key from the future
                pinned: true
                ---
                Body.
                """, out var file, out var error);

            Assert.True(ok, error);
            Assert.Equal("forward-compatible", file!.Slug);
        }

        [Theory]
        // Missing slug: without it there is no idempotency key, so seeding would repeat on every boot.
        [InlineData("---\ntitle: No slug\n---\nBody.")]
        // Missing title: nothing to render as the notice's heading.
        [InlineData("---\nslug: no-title\n---\nBody.")]
        [InlineData("no front matter at all")]
        [InlineData("---\nslug: unclosed\ntitle: Unclosed\nBody.")]
        [InlineData("---\nslug: bad-days\ntitle: Bad expiry\nexpiresAfterDays: soon\n---\nBody.")]
        [InlineData("---\nslug: negative-days\ntitle: Negative expiry\nexpiresAfterDays: -3\n---\nBody.")]
        [InlineData("---\nslug: bad-audience\ntitle: Bad audience\naudience: Nobody\n---\nBody.")]
        [InlineData("---\nslug: dupe\nslug: dupe-again\ntitle: Repeated key\n---\nBody.")]
        [InlineData("")]
        public void The_parser_rejects_malformed_input_with_a_reason(string content)
        {
            Assert.False(ChangesFile.TryParse(content, out var file, out var error));
            Assert.Null(file);
            // The message is the only thing an operator gets in the log, so it must actually say something.
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void A_title_only_notice_is_legal()
        {
            // An empty body is not malformed — a one-line maintenance heading is a legitimate notice.
            var ok = ChangesFile.TryParse("---\nslug: heading-only\ntitle: Back online\n---\n", out var file, out var error);

            Assert.True(ok, error);
            Assert.Equal(string.Empty, file!.BodyMarkdown);
        }

        // ── helpers ──────────────────────────────────────────────────────────────────

        private void Write(string fileName, string content)
            => File.WriteAllText(Path.Combine(_dir, fileName), content);

        private static string FileWith(string slug, string title)
            => $"---\nslug: {slug}\ntitle: {title}\n---\n\nBody of {slug}.\n";

        /// <summary>
        /// A store name derived from the temp directory, so "restart the container" is
        /// <see cref="SameDb"/> (a new context over the same store) while a different test is a different
        /// store entirely.
        /// </summary>
        private string StoreName => $"announcement-seeder-{Path.GetFileName(_dir)}";

        private AppDbContext NewDb() => SameDb();

        private AppDbContext SameDb()
            => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(StoreName)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics
                    .InMemoryEventId.TransactionIgnoredWarning))
                .Options);
    }
}
