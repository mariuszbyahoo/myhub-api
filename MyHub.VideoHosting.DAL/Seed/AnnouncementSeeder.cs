using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// Turns the <c>.changes/*.md</c> files shipped in the image into Announcement rows, once each, at
    /// startup — right after <c>db.Database.Migrate()</c>.
    ///
    /// <para>
    /// IDEMPOTENCY IS KEYED ON <see cref="AnnouncementSeedLog"/>, NOT ON Announcements, and that is the
    /// single most important thing about this class. If an admin deletes a seeded announcement, the log row
    /// stays behind, so the next container restart does NOT bring it back. Keyed on the announcements
    /// table instead, every deploy would resurrect a notice the instance owner had explicitly cleared.
    /// </para>
    /// <para>
    /// NOTHING here may stop the application from starting. A malformed file is logged at Error and
    /// skipped; an unexpected failure on one file is logged and the next file is still attempted. The
    /// migration gate already fails the container on a genuine schema problem, and adding a second reason
    /// for an instance to refuse to boot — over release-note prose — is not a trade worth making. The call
    /// site in DALExtensions wraps this in its own try/catch as the outer belt.
    /// </para>
    /// </summary>
    public static class AnnouncementSeeder
    {
        /// <summary>
        /// Directory holding the release-note files, relative to the content root. Rides into the image in
        /// the publish output — see the <c>.changes</c> Content item in the API csproj.
        /// </summary>
        public const string DefaultDirectoryName = ".changes";

        /// <summary>
        /// Seed every not-yet-seeded <c>*.md</c> in <paramref name="changesDirectory"/>. Returns how many
        /// announcements were inserted (0 is the normal steady state, and also what a missing directory
        /// produces).
        ///
        /// <para>
        /// <paramref name="nowUtc"/> is passed IN rather than read from the clock: PublishFromUtc,
        /// ExpiresUtc and the seed-log timestamp must all agree, and a test needs to place a boot at a
        /// chosen instant to prove that an expiry computed at seed time behaves.
        /// </para>
        /// <para>
        /// THE SEED MARKER IS NOT BUMPED by the move to LocalizedText, and that is correct rather than an
        /// oversight. Idempotency is keyed on <see cref="AnnouncementSeedLog"/>.Slug, the CONTENT of
        /// <c>.changes/*.md</c> has not changed, and this method only ever INSERTS — so an existing
        /// instance skipping the note it already has is exactly right: its row is converted in place by the
        /// LocalizeAnnouncementText migration, not re-seeded. A bump would be needed only if the prose
        /// itself changed and had to reach instances that already seeded the old text.
        /// </para>
        /// </summary>
        public static async Task<int> SeedAsync(
            AppDbContext db, string changesDirectory, ILogger logger, DateTime nowUtc,
            string? authoredLanguage = null, CancellationToken ct = default)
        {
            // The language the .changes prose is WRITTEN IN — deliberately NOT the instance's configured
            // DefaultLanguage. These files ship in the image and are authored by us, in English, whatever
            // an operator has set their fallback to; tagging an English release note "pl" because the
            // instance prefers Polish would be a lie about the data, and lying is worse than falling back.
            // A parameter rather than a constant only so a test can seed a non-English note, the same
            // reason nowUtc is one.
            var language = LanguagePolicy.IsValidCode(authoredLanguage)
                ? LanguagePolicy.NormalizeCode(authoredLanguage)
                : LanguagePolicy.FallbackLanguage;

            if (string.IsNullOrWhiteSpace(changesDirectory) || !Directory.Exists(changesDirectory))
            {
                // Not an error: a dev checkout or a stripped-down image legitimately has no release notes.
                logger.LogInformation("[announcements] no {Directory} directory; nothing to seed.", changesDirectory);
                return 0;
            }

            // Deterministic order, so two files that both (wrongly) claim one slug always resolve the same
            // way and the log line names the same loser every time.
            var paths = Directory.GetFiles(changesDirectory, "*.md")
                .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                .ToList();
            if (paths.Count == 0)
            {
                logger.LogInformation("[announcements] {Directory} holds no *.md files; nothing to seed.", changesDirectory);
                return 0;
            }

            var alreadySeeded = new HashSet<string>(
                await db.AnnouncementSeedLog.AsNoTracking().Select(l => l.Slug).ToListAsync(ct),
                StringComparer.Ordinal);

            var inserted = 0;
            foreach (var path in paths)
            {
                var fileName = Path.GetFileName(path);
                try
                {
                    var content = await File.ReadAllTextAsync(path, ct);
                    if (!ChangesFile.TryParse(content, out var parsed, out var error))
                    {
                        logger.LogError("[announcements] skipped {File}: {Error}.", fileName, error);
                        continue;
                    }

                    if (!alreadySeeded.Add(parsed!.Slug))
                    {
                        // Either seeded on an earlier boot (the steady state, and not worth a log line
                        // above Debug) or a duplicate slug inside this same run (worth one).
                        logger.LogDebug("[announcements] {File}: slug '{Slug}' already seeded; skipping.",
                            fileName, parsed.Slug);
                        continue;
                    }

                    db.Announcements.Add(new Announcement
                    {
                        Slug = parsed.Slug,
                        Kind = parsed.Kind,
                        // The new shape, with the file's single-language prose under the language it was
                        // WRITTEN IN. NOTHING here machine-translates: a .changes file carries one
                        // language, so the other configured languages stay ABSENT rather than being filled
                        // with a copy of the English. A reader who asks for Polish gets the English
                        // fallback (LocalizedText.Resolve) until a human translates the notice through
                        // the admin panel — which is exactly what the admin write path's completeness
                        // check will then force them to finish.
                        Title = LocalizedText.For(language, parsed.Title),
                        BodyMarkdown = LocalizedText.For(language, parsed.BodyMarkdown),
                        // Published as of THIS boot, not backdated to whenever the markdown was written —
                        // a fresh instance should see the notes it ships with, not a wall of expired ones.
                        PublishFromUtc = nowUtc,
                        ExpiresUtc = parsed.ExpiresAfterDays.HasValue
                            ? nowUtc.AddDays(parsed.ExpiresAfterDays.Value)
                            : null,
                        Audience = parsed.Audience,
                        Severity = parsed.Severity,
                        Source = AnnouncementSource.Seeded,
                        CreatedAtUtc = nowUtc
                    });
                    db.AnnouncementSeedLog.Add(new AnnouncementSeedLog
                    {
                        Slug = parsed.Slug,
                        SeededAtUtc = nowUtc
                    });

                    // ONE SaveChanges for both rows — which IS one transaction on a relational provider.
                    // That atomicity is the point: an announcement without its log row would be re-inserted
                    // on every restart, and a log row without its announcement would suppress the notice
                    // forever. Per file rather than per batch, so one bad file cannot roll back the good
                    // ones already written in this run.
                    await db.SaveChangesAsync(ct);
                    inserted++;
                    logger.LogInformation("[announcements] seeded '{Slug}' ({Kind}, {Audience}) from {File}.",
                        parsed.Slug, parsed.Kind, parsed.Audience, fileName);
                }
                catch (Exception ex)
                {
                    // Unreadable file, a slug that lost a race with a concurrently booting container, an
                    // unexpected provider error — log it and move to the next file. Never fatal.
                    logger.LogError(ex, "[announcements] failed to seed {File}; skipping.", fileName);
                    // The failed entries are still tracked; leaving them would make the NEXT file's
                    // SaveChanges retry them and fail again.
                    db.ChangeTracker.Clear();
                }
            }

            return inserted;
        }
    }
}
