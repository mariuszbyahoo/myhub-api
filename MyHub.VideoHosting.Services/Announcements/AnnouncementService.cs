using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Announcements
{
    /// <summary>
    /// THE owner of the announcement audience rule and of the admin write rules. See
    /// <see cref="IAnnouncementService"/> for the contract.
    /// </summary>
    public class AnnouncementService : IAnnouncementService
    {
        private readonly IAnnouncementRepository _repo;
        private readonly IUsersRepository _users;
        private readonly IEntitlementRepository _entitlements;
        private readonly ISettingsService _settings;

        public AnnouncementService(
            IAnnouncementRepository repo, IUsersRepository users, IEntitlementRepository entitlements,
            ISettingsService settings)
        {
            _repo = repo;
            _users = users;
            _entitlements = entitlements;
            _settings = settings;
        }

        public async Task<IReadOnlyList<ActiveAnnouncementDto>> GetActiveAsync(
            string userId, string? language = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userId)) return Array.Empty<ActiveAnnouncementDto>();
            var audiences = await ResolveAudiencesAsync(userId, ct);
            var (resolved, fallback) = ResolveLanguages(language);
            // ONE clock reading for the whole request, so the publish-from and expiry terms cannot be
            // judged against two different "now"s (the same discipline as EntitlementRepository).
            return await _repo.GetActive(audiences, userId, DateTime.UtcNow, resolved, fallback, ct);
        }

        /// <summary>
        /// The language to serve and the language to fall back to, read from the settings singleton
        /// (IMemoryCache-backed, so this is not a DB round trip per poll). An unsupported or absent request
        /// resolves to the instance default rather than being refused — see
        /// <see cref="IAnnouncementService.GetActiveAsync"/> for why this surface falls back where the
        /// public pages 404.
        /// </summary>
        private (string language, string defaultLanguage) ResolveLanguages(string? requested)
        {
            var settings = _settings.Get();
            return (LanguagePolicy.ResolveRequested(settings, requested), LanguagePolicy.DefaultLanguage(settings));
        }

        /// <summary>The default page size, and the cap. See <see cref="IAnnouncementService.GetHistoryAsync"/>.</summary>
        internal const int DefaultHistoryTake = 50;
        internal const int MaxHistoryTake = 100;

        public async Task<AnnouncementHistoryPage> GetHistoryAsync(
            string userId, int? take, string? cursor, string? language = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userId)) return new AnnouncementHistoryPage();

            // CLAMPED, not rejected. A client that asks for 5000 wants "as many as you will give me", and
            // a 400 there only teaches it to guess the cap. Non-positive falls back to the default rather
            // than to zero, which would look to a paging caller like an empty history.
            var pageSize = take is > 0 ? Math.Min(take.Value, MaxHistoryTake) : DefaultHistoryTake;

            var audiences = await ResolveAudiencesAsync(userId, ct);

            DateTime? afterPublishFrom = null;
            Guid? afterId = null;
            if (AnnouncementHistoryCursor.TryDecode(cursor, out var cursorPublishFrom, out var cursorId))
            {
                afterPublishFrom = cursorPublishFrom;
                afterId = cursorId;
            }

            var (resolved, fallback) = ResolveLanguages(language);

            // ONE clock reading for the whole request, the same discipline as GetActiveAsync.
            var rows = await _repo.GetHistory(
                audiences, userId, DateTime.UtcNow, afterPublishFrom, afterId, pageSize, resolved, fallback, ct);

            // The repository hands back one row more than asked for when there is a further page. Trim it
            // and turn the LAST ROW OF THIS PAGE into the next cursor — not the probe row, which the
            // caller has not seen yet and must therefore still be served.
            var hasMore = rows.Count > pageSize;
            var items = hasMore ? rows.Take(pageSize).ToList() : rows.ToList();

            return new AnnouncementHistoryPage
            {
                Items = items,
                NextCursor = hasMore && items.Count > 0
                    ? AnnouncementHistoryCursor.Encode(items[^1].PublishFromUtc, items[^1].Id)
                    : null
            };
        }

        public async Task<bool> DismissAsync(Guid announcementId, string userId, CancellationToken ct = default)
        {
            if (announcementId == Guid.Empty || string.IsNullOrWhiteSpace(userId)) return false;

            var announcement = await _repo.GetById(announcementId, ct);
            if (announcement == null) return false;

            // The audience check on the WRITE path, not just the read path. Without it, a caller who is
            // not in the audience could still write a dismissal row for an announcement they can never
            // see — harmless in effect, but it confirms the id exists, and "dismiss is just an upsert"
            // is precisely how an audience filter ends up being one-sided.
            var audiences = await ResolveAudiencesAsync(userId, ct);
            if (!audiences.Contains(announcement.Audience)) return false;

            return await _repo.Dismiss(announcementId, userId, DateTime.UtcNow, ct);
        }

        public Task<IReadOnlyList<AnnouncementDto>> GetAllAsync(CancellationToken ct = default)
            => _repo.GetAll(ct);

        public Task<AnnouncementDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => _repo.GetById(id, ct);

        public async Task<AnnouncementWriteResult> CreateAsync(UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default)
        {
            var slug = Normalize(request.Slug);
            if (slug != null && await _repo.SlugTakenByAnother(slug, Guid.Empty, ct))
                return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.SlugTaken };

            var nowUtc = DateTime.UtcNow;
            var created = await _repo.Add(new AnnouncementDto
            {
                Slug = slug,
                Kind = request.Kind,
                // Per-language trim of the title (whitespace round a headline is always a paste artefact)
                // and none of the body (markdown indentation is content) — the same split the single-
                // language code made, applied to every language rather than to one string.
                Title = NormalizeTitle(request.Title),
                BodyMarkdown = NormalizeBody(request.BodyMarkdown),
                // An absent PublishFromUtc means "now" rather than default(DateTime): a 0001-01-01 row
                // would be permanently visible AND sort last, which is not a state anyone asked for.
                PublishFromUtc = request.PublishFromUtc ?? nowUtc,
                ExpiresUtc = request.ExpiresUtc,
                WindowStartUtc = request.WindowStartUtc,
                WindowEndUtc = request.WindowEndUtc,
                Audience = request.Audience,
                Severity = request.Severity,
                // Server-owned, never client-supplied.
                Source = AnnouncementSource.Admin,
                CreatedAtUtc = nowUtc,
                CreatedByUserId = adminUserId
            }, ct);

            return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.Ok, Announcement = created };
        }

        public async Task<AnnouncementWriteResult> UpdateAsync(Guid id, UpsertAnnouncementRequest request, string? adminUserId, CancellationToken ct = default)
        {
            var existing = await _repo.GetById(id, ct);
            if (existing == null) return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.NotFound };

            var slug = Normalize(request.Slug);

            // A SEEDED row's slug is frozen: it is the key AnnouncementSeedLog records, so renaming it
            // would make the next restart insert the same announcement again under the old slug. Editing
            // everything else about a seeded row is explicitly allowed. A panel that round-trips the row
            // unchanged sends the same slug and never sees this.
            if (existing.Source == AnnouncementSource.Seeded && !string.Equals(slug, existing.Slug, StringComparison.Ordinal))
                return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.SlugImmutable };

            if (slug != null && await _repo.SlugTakenByAnother(slug, id, ct))
                return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.SlugTaken };

            var updated = new AnnouncementDto
            {
                Id = id,
                Slug = slug,
                Kind = request.Kind,
                Title = NormalizeTitle(request.Title),
                BodyMarkdown = NormalizeBody(request.BodyMarkdown),
                PublishFromUtc = request.PublishFromUtc ?? existing.PublishFromUtc,
                ExpiresUtc = request.ExpiresUtc,
                WindowStartUtc = request.WindowStartUtc,
                WindowEndUtc = request.WindowEndUtc,
                Audience = request.Audience,
                Severity = request.Severity,
                // Provenance is carried over, NOT reset to Admin — the repository ignores it on update
                // anyway, and passing the real value keeps the returned DTO honest.
                Source = existing.Source,
                CreatedAtUtc = existing.CreatedAtUtc,
                // Stamped with the editing admin: there is no separate UpdatedBy column, and "who last
                // wrote this row" is the more useful fact for the panel than "who first did".
                CreatedByUserId = adminUserId
            };

            if (!await _repo.Update(updated, ct))
                return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.NotFound };

            return new AnnouncementWriteResult { Outcome = AnnouncementWriteOutcome.Ok, Announcement = updated };
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
            => _repo.Delete(id, ct);

        public async Task<IReadOnlyCollection<AnnouncementAudience>> ResolveAudiencesAsync(string userId, CancellationToken ct = default)
        {
            var audiences = new HashSet<AnnouncementAudience>();
            if (string.IsNullOrWhiteSpace(userId)) return audiences;

            // Everyone == "any AUTHENTICATED user". There is no anonymous announcement surface, so simply
            // being identified is the whole qualification.
            audiences.Add(AnnouncementAudience.Everyone);

            // Role and subscription state are read LIVE from the store, never from the JWT role claim —
            // same reasoning as ContentAccessResolver: the claim conflates admin authority with
            // subscription tier and can lag the DB by a whole token lifetime.
            if (await _users.IsUserAdmin(userId))
            {
                // The admin sees everything, including Subscribers-addressed rows. Consistent with the
                // admin bypass every other access decision in this codebase makes, and correct for this
                // channel specifically: the admin IS the person who authors viewer-facing announcements,
                // so hiding them from the panel's own preview would be the surprising behaviour.
                audiences.Add(AnnouncementAudience.AdminOnly);
                audiences.Add(AnnouncementAudience.Subscribers);
                return audiences;
            }

            if (await HoldsPaidAccessAsync(userId)) audiences.Add(AnnouncementAudience.Subscribers);
            return audiences;
        }

        /// <summary>
        /// "Currently a paying customer": an open subscription window OR at least one ACTIVE, STARTED
        /// entitlement. Both count — a one-time buyer is a customer too, and treating only subscribers as
        /// such would silently exclude every buyer on an instance that sells no subscription at all.
        ///
        /// <para>
        /// Built from the existing IUsersRepository/IEntitlementRepository surface rather than a new
        /// "has any entitlement" query: this runs behind a 60-second cache header on the only endpoint
        /// that calls it, and a user's entitlement list is small (it is the same list the owned-content UI
        /// renders). Not worth widening a repository contract that several test doubles implement.
        /// </para>
        /// </summary>
        private async Task<bool> HoldsPaidAccessAsync(string userId)
        {
            if (await _users.IsUserSubscriber(userId)) return true;

            var nowUtc = DateTime.UtcNow;
            var entitlements = await _entitlements.GetUserEntitlements(userId);
            // The SAME activeness predicate the access resolver enforces (EntitlementRepository
            // .HasVideoEntitlement): not withdrawn, and the cooling-off window has actually opened. A NULL
            // AccessFromUtc is not active — it can only mean a row of unknown provenance.
            return entitlements.Any(e =>
                e.WithdrawnAtUtc == null && e.AccessFromUtc != null && e.AccessFromUtc <= nowUtc);
        }

        private static string? Normalize(string? slug)
            => string.IsNullOrWhiteSpace(slug) ? null : slug.Trim();

        /// <summary>Trimmed per language, blanks dropped, codes lowercased. Never NULL.</summary>
        private static LocalizedText NormalizeTitle(LocalizedText? title)
            => title?.Normalized(trimValues: true) ?? new LocalizedText();

        /// <summary>Blanks dropped and codes lowercased, but values left VERBATIM — markdown indentation
        /// is content, and the single-language code did not trim the body either.</summary>
        private static LocalizedText NormalizeBody(LocalizedText? body)
            => body?.Normalized() ?? new LocalizedText();
    }
}
