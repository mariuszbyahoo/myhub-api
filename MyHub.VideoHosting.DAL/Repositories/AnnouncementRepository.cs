using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>EF Core implementation of <see cref="IAnnouncementRepository"/>.</summary>
    public class AnnouncementRepository : IAnnouncementRepository
    {
        private readonly AppDbContext _ctx;

        public AnnouncementRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        public async Task<IReadOnlyList<ActiveAnnouncementDto>> GetActive(
            IReadOnlyCollection<AnnouncementAudience> audiences, string userId, DateTime nowUtc,
            string language, string defaultLanguage, CancellationToken ct = default)
        {
            // No audience means nothing is addressed to this caller. Short-circuit rather than emit a
            // `WHERE Audience IN ()`, which is a provider-specific corner best not relied on.
            if (audiences == null || audiences.Count == 0) return Array.Empty<ActiveAnnouncementDto>();

            // Same case normalisation as EntitlementRepository: the JWT `nameid` claim is UPPER-cased by
            // JwtGenerator while AspNetUsers.Id — and therefore the dismissal rows we write — is lowercase.
            // A case-sensitive compare here would silently resurrect every announcement the user has
            // already dismissed on every poll.
            var loweredUserId = (userId ?? string.Empty).ToLower();
            var audienceList = audiences.Distinct().ToList();

            // The filtering, ordering and the dismissal anti-join all stay in SQL; only the two TEXT columns
            // are brought back as their stored LocalizedText and resolved below. Picking a language
            // server-side in SQL is not an option worth reaching for: Title/BodyMarkdown are jsonb behind an
            // EF value converter, so `a.Title[language]` has no translation, and the row count here is a
            // handful by construction (the /active window, minus dismissals).
            var rows = await _ctx.Announcements.AsNoTracking()
                .Where(a => audienceList.Contains(a.Audience)
                            && a.PublishFromUtc <= nowUtc
                            && (a.ExpiresUtc == null || a.ExpiresUtc > nowUtc)
                            // The dismissal filter is part of the QUERY, not a post-fetch pass, so a reader
                            // with a long dismissal history does not pull rows across the wire to drop them.
                            && !_ctx.AnnouncementDismissals.Any(d =>
                                d.AnnouncementId == a.Id && d.UserId == loweredUserId))
                // Warning above Info (the ordinals are ordered for exactly this), then newest first.
                .OrderByDescending(a => a.Severity)
                .ThenByDescending(a => a.PublishFromUtc)
                .Select(a => new
                {
                    a.Id,
                    a.Slug,
                    a.Kind,
                    a.Title,
                    a.BodyMarkdown,
                    a.Severity,
                    a.PublishFromUtc,
                    a.ExpiresUtc,
                    a.WindowStartUtc,
                    a.WindowEndUtc
                })
                .ToListAsync(ct);

            return rows.Select(a => new ActiveAnnouncementDto
            {
                Id = a.Id,
                Slug = a.Slug,
                Kind = a.Kind,
                // ONE language on the wire, never the map: the popup must not have to know the shape.
                // Resolve never throws and never returns null — a reader who asked for a language this
                // notice was never translated into gets the instance default rather than an empty modal.
                Title = Resolve(a.Title, language, defaultLanguage),
                BodyMarkdown = Resolve(a.BodyMarkdown, language, defaultLanguage),
                Severity = a.Severity,
                PublishFromUtc = a.PublishFromUtc,
                ExpiresUtc = a.ExpiresUtc,
                WindowStartUtc = a.WindowStartUtc,
                WindowEndUtc = a.WindowEndUtc
            }).ToList();
        }

        public async Task<IReadOnlyList<AnnouncementHistoryItemDto>> GetHistory(
            IReadOnlyCollection<AnnouncementAudience> audiences, string userId, DateTime nowUtc,
            DateTime? afterPublishFromUtc, Guid? afterId, int take,
            string language, string defaultLanguage, CancellationToken ct = default)
        {
            if (audiences == null || audiences.Count == 0) return Array.Empty<AnnouncementHistoryItemDto>();
            if (take <= 0) return Array.Empty<AnnouncementHistoryItemDto>();

            var loweredUserId = (userId ?? string.Empty).ToLower();
            var audienceList = audiences.Distinct().ToList();

            var query = _ctx.Announcements.AsNoTracking()
                // NOTE THE ABSENCE of an ExpiresUtc term. This list answers "what have I been sent?", not
                // "what should pop up?" — an expired notice is still something the reader was sent, and
                // making it unreachable the moment it lapses is the bug this method exists to fix.
                .Where(a => audienceList.Contains(a.Audience) && a.PublishFromUtc <= nowUtc);

            // The COARSE half of the keyset predicate, and the only half the database can be trusted with:
            // `<=` on the timestamp alone. The Id tiebreak is settled below, in memory, because Postgres
            // orders uuids by their bytes while .NET's Guid comparer orders them field by field — so a
            // tiebreak split across the two would page differently in production than it does in the
            // InMemory-backed tests. Doing BOTH the ordering and the cursor test client-side, with one
            // comparer, is what makes the two agree.
            if (afterPublishFromUtc != null)
                query = query.Where(a => a.PublishFromUtc <= afterPublishFromUtc.Value);

            // The dismissal lookup STAYS in SQL (see below); only the language resolution happens after
            // materialization, because Title/BodyMarkdown are jsonb behind an EF value converter and
            // LocalizedText.Resolve has no SQL translation. Same trade as GetActive.
            var rows = await query
                .Select(a => new
                {
                    a.Id,
                    a.Kind,
                    a.Title,
                    a.BodyMarkdown,
                    a.Severity,
                    a.PublishFromUtc,
                    a.ExpiresUtc,
                    a.WindowStartUtc,
                    a.WindowEndUtc,
                    // A correlated read rather than a post-fetch second query: "when did I dismiss this"
                    // is per-row per-caller, and fetching the dismissal set separately would mean holding
                    // a reader's whole dismissal history in memory to answer it.
                    DismissedAtUtc = _ctx.AnnouncementDismissals
                        .Where(d => d.AnnouncementId == a.Id && d.UserId == loweredUserId)
                        .Select(d => (DateTime?)d.DismissedAtUtc)
                        .FirstOrDefault()
                })
                // Materialize BEFORE mapping: the mapping calls Resolve, which the provider cannot
                // translate, and leaving it inside the IQueryable would make this a translation failure
                // rather than a projection.
                .ToListAsync(ct);

            var items = rows.Select(a => new AnnouncementHistoryItemDto
            {
                Id = a.Id,
                Kind = a.Kind,
                // Resolved to ONE language, same rule and same never-error fallback as GetActive.
                Title = Resolve(a.Title, language, defaultLanguage),
                BodyMarkdown = Resolve(a.BodyMarkdown, language, defaultLanguage),
                Severity = a.Severity,
                PublishFromUtc = a.PublishFromUtc,
                ExpiresUtc = a.ExpiresUtc,
                WindowStartUtc = a.WindowStartUtc,
                WindowEndUtc = a.WindowEndUtc,
                DismissedAtUtc = a.DismissedAtUtc
            }).ToList();

            // Unbounded on purpose, and bounded in practice: the pre-filter above already caps this at the
            // rows at-or-older-than the cursor, and an instance publishes a handful of announcements a
            // year. A SQL-side Take cannot be added without the Id tiebreak being decided in SQL too —
            // see above — and the ticket that introduced this endpoint explicitly called the paging
            // precaution rather than need.
            IEnumerable<AnnouncementHistoryItemDto> ordered = items
                .OrderByDescending(a => a.PublishFromUtc)
                .ThenByDescending(a => a.Id);

            if (afterPublishFromUtc != null && afterId != null)
                ordered = ordered.Where(a =>
                    a.PublishFromUtc < afterPublishFromUtc.Value
                    || (a.PublishFromUtc == afterPublishFromUtc.Value
                        && Comparer<Guid>.Default.Compare(a.Id, afterId.Value) < 0));

            return ordered.Take(take + 1).ToList();
        }

        public async Task<bool> Dismiss(Guid announcementId, string userId, DateTime dismissedAtUtc, CancellationToken ct = default)
        {
            if (announcementId == Guid.Empty || string.IsNullOrWhiteSpace(userId)) return false;
            var loweredUserId = userId.ToLower();

            if (!await _ctx.Announcements.AsNoTracking().AnyAsync(a => a.Id == announcementId, ct)) return false;

            // Already dismissed → report success without writing. The composite PK would reject a second
            // insert anyway; checking first turns "the DB refused it" into the intended no-op, so a
            // double-click is a plain 204 rather than a 500 the caller has to interpret.
            if (await _ctx.AnnouncementDismissals.AsNoTracking()
                    .AnyAsync(d => d.AnnouncementId == announcementId && d.UserId == loweredUserId, ct))
                return true;

            _ctx.AnnouncementDismissals.Add(new AnnouncementDismissal
            {
                AnnouncementId = announcementId,
                UserId = loweredUserId,
                DismissedAtUtc = dismissedAtUtc
            });

            try
            {
                await _ctx.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Two concurrent dismisses of the same announcement by the same user (the popup's
                // close button double-fired, or a retried request): the composite PK rejects the loser.
                // That is the outcome we wanted anyway — the dismissal exists — so it is success, not an
                // error. Detach the failed entry so this DbContext is reusable for the rest of the request.
                // ONLY the unique violation means "already dismissed": any other DbUpdateException (FK
                // violation because the announcement was deleted meanwhile, outage…) propagates — the
                // dismissal was NOT stored and must not be reported as if it were.
                _ctx.ChangeTracker.Clear();
            }
            return true;
        }

        public async Task<AnnouncementDto?> GetById(Guid id, CancellationToken ct = default)
            => await _ctx.Announcements.AsNoTracking().Where(a => a.Id == id).Select(Projection).FirstOrDefaultAsync(ct);

        public async Task<IReadOnlyList<AnnouncementDto>> GetAll(CancellationToken ct = default)
            => await _ctx.Announcements.AsNoTracking()
                .OrderByDescending(a => a.PublishFromUtc)
                .ThenByDescending(a => a.CreatedAtUtc)
                .Select(Projection)
                .ToListAsync(ct);

        public async Task<AnnouncementDto> Add(AnnouncementDto announcement, CancellationToken ct = default)
        {
            var dao = new Announcement
            {
                Slug = NormalizeSlug(announcement.Slug),
                Kind = announcement.Kind,
                Title = NormalizeText(announcement.Title),
                BodyMarkdown = NormalizeText(announcement.BodyMarkdown),
                PublishFromUtc = announcement.PublishFromUtc,
                ExpiresUtc = announcement.ExpiresUtc,
                WindowStartUtc = announcement.WindowStartUtc,
                WindowEndUtc = announcement.WindowEndUtc,
                Audience = announcement.Audience,
                Severity = announcement.Severity,
                Source = announcement.Source,
                CreatedAtUtc = announcement.CreatedAtUtc,
                CreatedByUserId = announcement.CreatedByUserId
            };
            _ctx.Announcements.Add(dao);
            await _ctx.SaveChangesAsync(ct);
            announcement.Id = dao.Id;
            announcement.Slug = dao.Slug;
            return announcement;
        }

        public async Task<bool> Update(AnnouncementDto announcement, CancellationToken ct = default)
        {
            var dao = await _ctx.Announcements.FirstOrDefaultAsync(a => a.Id == announcement.Id, ct);
            if (dao == null) return false;

            dao.Slug = NormalizeSlug(announcement.Slug);
            dao.Kind = announcement.Kind;
            // A NEW map is assigned rather than the existing one mutated, so the ValueComparer's snapshot
            // comparison sees a change. (It would see one either way — the comparer serializes — but
            // assigning is what makes that independent of how the caller built the DTO.)
            dao.Title = NormalizeText(announcement.Title);
            dao.BodyMarkdown = NormalizeText(announcement.BodyMarkdown);
            dao.PublishFromUtc = announcement.PublishFromUtc;
            dao.ExpiresUtc = announcement.ExpiresUtc;
            dao.WindowStartUtc = announcement.WindowStartUtc;
            dao.WindowEndUtc = announcement.WindowEndUtc;
            dao.Audience = announcement.Audience;
            dao.Severity = announcement.Severity;
            // Source and CreatedAtUtc are NOT assignable through this path — see the interface. An edit
            // must not launder a seeded row into an admin row, or the slug-immutability rule loses the
            // only thing it keys on.
            dao.CreatedByUserId = announcement.CreatedByUserId;

            await _ctx.SaveChangesAsync(ct);
            return true;
        }

        public async Task<bool> Delete(Guid id, CancellationToken ct = default)
        {
            var dao = await _ctx.Announcements.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (dao == null) return false;
            _ctx.Announcements.Remove(dao);
            await _ctx.SaveChangesAsync(ct);
            return true;
        }

        public async Task<bool> SlugTakenByAnother(string slug, Guid exceptId, CancellationToken ct = default)
        {
            var normalized = NormalizeSlug(slug);
            if (normalized == null) return false;
            return await _ctx.Announcements.AsNoTracking()
                .AnyAsync(a => a.Slug == normalized && a.Id != exceptId, ct);
        }

        /// <summary>
        /// Blank in, NULL out. The unique index treats NULLs as distinct but two empty STRINGS as a
        /// collision, so an admin panel that posts <c>"slug": ""</c> on two different announcements would
        /// hit a 500 on the second one. Normalising at the single write seam is cheaper than trusting
        /// every caller.
        /// </summary>
        private static string? NormalizeSlug(string? slug)
            => string.IsNullOrWhiteSpace(slug) ? null : slug.Trim();

        /// <summary>
        /// One language out of a stored map, for the two READER projections. A NULL map (only reachable
        /// from a hand-edited row, since the columns are NOT NULL) reads as the empty string rather than
        /// throwing — the popup showing a blank line beats /active returning a 500 for every caller.
        /// </summary>
        private static string Resolve(LocalizedText? value, string language, string defaultLanguage)
            => value?.Resolve(language, defaultLanguage) ?? string.Empty;

        /// <summary>
        /// Blank translations OUT, language codes lowercased, and never NULL — the write-path counterpart
        /// to <see cref="NormalizeSlug"/>, applied at this single seam rather than trusted to every caller.
        /// An admin panel that posts <c>{"en":"t","pl":""}</c> must store an ABSENT Polish translation, not
        /// an empty one: "never invent a translation" only holds if a blank cannot masquerade as a present
        /// one for every completeness check that comes after.
        /// </summary>
        private static LocalizedText NormalizeText(LocalizedText? value)
            => value?.Normalized() ?? new LocalizedText();

        /// <summary>One projection, shared by the by-id and list-all reads so they cannot drift apart.</summary>
        private static readonly System.Linq.Expressions.Expression<Func<Announcement, AnnouncementDto>> Projection =
            a => new AnnouncementDto
            {
                Id = a.Id,
                Slug = a.Slug,
                Kind = a.Kind,
                Title = a.Title,
                BodyMarkdown = a.BodyMarkdown,
                PublishFromUtc = a.PublishFromUtc,
                ExpiresUtc = a.ExpiresUtc,
                WindowStartUtc = a.WindowStartUtc,
                WindowEndUtc = a.WindowEndUtc,
                Audience = a.Audience,
                Severity = a.Severity,
                Source = a.Source,
                CreatedAtUtc = a.CreatedAtUtc,
                CreatedByUserId = a.CreatedByUserId
            };
    }
}
