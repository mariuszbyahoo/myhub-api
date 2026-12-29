using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Services.Announcements;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The audience rule, the /active window, and the admin write rules — asserted through the REAL
    /// <see cref="AnnouncementRepository"/> over an InMemory store, with only the identity/billing side
    /// (roles, subscription, entitlements) faked.
    ///
    /// <para>
    /// The repository is deliberately not stubbed: the audience filter, the dismissal anti-join and the
    /// publish/expiry predicate are all EXPRESSED AS A QUERY, so a fake repository would assert the test's
    /// own reimplementation of them rather than the shipped one.
    /// </para>
    /// </summary>
    public class AnnouncementServiceTests
    {
        private const string AdminId = "admin-user-id";
        private const string SubscriberId = "subscriber-user-id";
        private const string BuyerId = "buyer-user-id";
        private const string PlainId = "plain-user-id";

        // ── audience filtering, one group per Audience value ─────────────────────────

        [Fact]
        public async Task An_Everyone_announcement_reaches_every_authenticated_caller()
        {
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.Everyone, "Everyone"));

            foreach (var userId in new[] { AdminId, SubscriberId, BuyerId, PlainId })
                Assert.Equal("Everyone", Assert.Single(await service.GetActiveAsync(userId)).Title);
        }

        [Fact]
        public async Task A_Subscribers_announcement_reaches_subscribers_and_one_time_buyers_only()
        {
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.Subscribers, "Subscribers"));

            Assert.Single(await service.GetActiveAsync(SubscriberId));
            // A one-time buyer holding an active entitlement is a paying customer too. Treating only
            // subscribers as customers would silently exclude every buyer on an instance that sells no
            // subscription at all.
            Assert.Single(await service.GetActiveAsync(BuyerId));
            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task An_AdminOnly_announcement_reaches_nobody_but_the_admin()
        {
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.AdminOnly, "AdminOnly"));

            Assert.Single(await service.GetActiveAsync(AdminId));
            Assert.Empty(await service.GetActiveAsync(SubscriberId));
            Assert.Empty(await service.GetActiveAsync(BuyerId));
            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task The_admin_sees_all_three_audiences()
        {
            // The admin bypass every other access decision in this codebase makes, and correct for this
            // channel specifically: the admin is the person who AUTHORS viewer-facing notices, so hiding
            // them from the panel's own view would be the surprising behaviour.
            var (service, db) = Build();
            Seed(db,
                Announcement(AnnouncementAudience.Everyone, "Everyone"),
                Announcement(AnnouncementAudience.Subscribers, "Subscribers"),
                Announcement(AnnouncementAudience.AdminOnly, "AdminOnly"));

            Assert.Equal(3, (await service.GetActiveAsync(AdminId)).Count);
        }

        [Fact]
        public async Task A_withdrawn_or_not_yet_started_entitlement_does_not_make_a_subscriber()
        {
            // The SAME activeness predicate the access resolver enforces: not withdrawn, and the
            // cooling-off window has actually opened. A buyer who withdrew is no longer a customer, and one
            // still inside a DelayedAccess window has not started being one.
            var (service, db) = Build(configure: fakes =>
            {
                fakes.Entitlements.Owned[PlainId] = new List<EntitlementInfo>
                {
                    new() { AccessFromUtc = DateTime.UtcNow.AddDays(-1), WithdrawnAtUtc = DateTime.UtcNow },
                    new() { AccessFromUtc = DateTime.UtcNow.AddDays(3), WithdrawnAtUtc = null },
                    new() { AccessFromUtc = null, WithdrawnAtUtc = null }
                };
            });
            Seed(db, Announcement(AnnouncementAudience.Subscribers, "Subscribers"));

            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task An_anonymous_caller_has_no_audiences_at_all()
        {
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.Everyone, "Everyone"));

            Assert.Empty(await service.GetActiveAsync(""));
            Assert.Empty(await service.ResolveAudiencesAsync(null!));
        }

        // ── the /active window ───────────────────────────────────────────────────────

        [Fact]
        public async Task An_expired_announcement_is_absent()
        {
            var (service, db) = Build();
            var expired = Announcement(AnnouncementAudience.Everyone, "Expired");
            expired.PublishFromUtc = DateTime.UtcNow.AddDays(-10);
            expired.ExpiresUtc = DateTime.UtcNow.AddDays(-1);
            Seed(db, expired);

            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task A_future_publish_date_is_absent()
        {
            var (service, db) = Build();
            var scheduled = Announcement(AnnouncementAudience.Everyone, "Scheduled");
            scheduled.PublishFromUtc = DateTime.UtcNow.AddDays(1);
            Seed(db, scheduled);

            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task A_null_expiry_never_expires()
        {
            var (service, db) = Build();
            var evergreen = Announcement(AnnouncementAudience.Everyone, "Evergreen");
            evergreen.PublishFromUtc = DateTime.UtcNow.AddYears(-2);
            evergreen.ExpiresUtc = null;
            Seed(db, evergreen);

            Assert.Single(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task Warnings_sort_above_info_then_newest_first()
        {
            var (service, db) = Build();
            var oldInfo = Announcement(AnnouncementAudience.Everyone, "old info");
            oldInfo.PublishFromUtc = DateTime.UtcNow.AddDays(-5);
            var newInfo = Announcement(AnnouncementAudience.Everyone, "new info");
            newInfo.PublishFromUtc = DateTime.UtcNow.AddDays(-1);
            var warning = Announcement(AnnouncementAudience.Everyone, "warning");
            warning.Severity = AnnouncementSeverity.Warning;
            warning.PublishFromUtc = DateTime.UtcNow.AddDays(-9);
            Seed(db, oldInfo, newInfo, warning);

            var active = await service.GetActiveAsync(PlainId);

            // The warning first DESPITE being the oldest — severity outranks recency, which is the whole
            // reason the Severity ordinals are ordered the way they are.
            Assert.Equal(new[] { "warning", "new info", "old info" }, active.Select(a => a.Title).ToArray());
        }

        [Fact]
        public async Task No_announcements_is_an_empty_list_not_a_failure()
        {
            var (service, _) = Build();

            Assert.Empty(await service.GetActiveAsync(AdminId));
        }

        // ── dismissal ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_dismissed_announcement_disappears_for_that_user_only()
        {
            var (service, db) = Build();
            var announcement = Announcement(AnnouncementAudience.Everyone, "Everyone");
            Seed(db, announcement);

            Assert.True(await service.DismissAsync(announcement.Id, PlainId));

            Assert.Empty(await service.GetActiveAsync(PlainId));
            // Somebody else's dismissal must not hide it from everyone.
            Assert.Single(await service.GetActiveAsync(SubscriberId));
        }

        [Fact]
        public async Task Dismissing_twice_is_idempotent()
        {
            var (service, db) = Build();
            var announcement = Announcement(AnnouncementAudience.Everyone, "Everyone");
            Seed(db, announcement);

            Assert.True(await service.DismissAsync(announcement.Id, PlainId));
            // The second call is the double-fired close button. It must succeed, not conflict.
            Assert.True(await service.DismissAsync(announcement.Id, PlainId));

            Assert.Equal(1, db.AnnouncementDismissals.Count());
        }

        [Fact]
        public async Task Dismissing_is_case_insensitive_in_the_user_id()
        {
            // The JWT `nameid` claim is UPPER-cased by JwtGenerator while AspNetUsers.Id is lowercase. A
            // case-sensitive compare here would resurrect every dismissed announcement on the next poll.
            var (service, db) = Build();
            var announcement = Announcement(AnnouncementAudience.Everyone, "Everyone");
            Seed(db, announcement);

            Assert.True(await service.DismissAsync(announcement.Id, PlainId.ToUpperInvariant()));

            Assert.Empty(await service.GetActiveAsync(PlainId));
            Assert.Empty(await service.GetActiveAsync(PlainId.ToUpperInvariant()));
        }

        [Fact]
        public async Task Dismissing_an_announcement_outside_your_audience_fails_like_a_missing_one()
        {
            // The audience check on the WRITE path too. Otherwise "dismiss" confirms an id exists for an
            // announcement the caller may never read — the usual way an audience filter ends up one-sided.
            var (service, db) = Build();
            var adminOnly = Announcement(AnnouncementAudience.AdminOnly, "AdminOnly");
            Seed(db, adminOnly);

            Assert.False(await service.DismissAsync(adminOnly.Id, PlainId));
            Assert.False(await service.DismissAsync(Guid.NewGuid(), PlainId));

            Assert.Empty(db.AnnouncementDismissals);
        }

        // ── /history: the bell must survive expiry ───────────────────────────────────

        [Fact]
        public async Task An_expired_announcement_is_gone_from_active_but_still_in_history()
        {
            // THE regression this endpoint exists to prevent. The bell used to read /active, so the moment
            // ExpiresUtc passed, a notice the reader may never have opened became permanently unreachable.
            var (service, db) = Build();
            var expired = Announcement(AnnouncementAudience.Everyone, "Expired");
            expired.PublishFromUtc = DateTime.UtcNow.AddDays(-10);
            expired.ExpiresUtc = DateTime.UtcNow.AddDays(-1);
            Seed(db, expired);

            Assert.Empty(await service.GetActiveAsync(PlainId));

            var history = await service.GetHistoryAsync(PlainId, null, null);

            var item = Assert.Single(history.Items);
            Assert.Equal("Expired", item.Title);
            // The expiry is REPORTED, just not applied — the reader can tell a lapsed window from a live one.
            Assert.NotNull(item.ExpiresUtc);
            Assert.Null(history.NextCursor);
        }

        [Fact]
        public async Task A_future_publish_date_is_absent_from_history_too()
        {
            // "Published to me" is the whole membership test, and a scheduled announcement has not been.
            // Without this term, /history would be a preview of the admin's drafts.
            var (service, db) = Build();
            var scheduled = Announcement(AnnouncementAudience.Everyone, "Scheduled");
            scheduled.PublishFromUtc = DateTime.UtcNow.AddDays(1);
            Seed(db, scheduled);

            Assert.Empty(await service.GetActiveAsync(PlainId));
            Assert.Empty((await service.GetHistoryAsync(PlainId, null, null)).Items);
        }

        [Fact]
        public async Task A_dismissed_announcement_stays_in_history_and_says_when_it_was_dismissed()
        {
            var (service, db) = Build();
            var announcement = Announcement(AnnouncementAudience.Everyone, "Everyone");
            Seed(db, announcement);
            await service.DismissAsync(announcement.Id, PlainId);

            var mine = Assert.Single((await service.GetHistoryAsync(PlainId, null, null)).Items);
            Assert.Equal(announcement.Id, mine.Id);
            Assert.NotNull(mine.DismissedAtUtc);

            // …and it is MY dismissal, not a global flag: nobody else's history is stamped by it.
            var theirs = Assert.Single((await service.GetHistoryAsync(SubscriberId, null, null)).Items);
            Assert.Null(theirs.DismissedAtUtc);

            // The popup still loses it, which is the point of dismissing in the first place.
            Assert.Empty(await service.GetActiveAsync(PlainId));
        }

        [Fact]
        public async Task History_applies_exactly_the_same_audience_rule_as_active()
        {
            var (service, db) = Build();
            Seed(db,
                Announcement(AnnouncementAudience.Everyone, "Everyone"),
                Announcement(AnnouncementAudience.Subscribers, "Subscribers"),
                Announcement(AnnouncementAudience.AdminOnly, "AdminOnly"));

            foreach (var userId in new[] { AdminId, SubscriberId, BuyerId, PlainId })
            {
                var active = (await service.GetActiveAsync(userId)).Select(a => a.Title).OrderBy(t => t);
                var history = (await service.GetHistoryAsync(userId, null, null)).Items.Select(a => a.Title).OrderBy(t => t);

                // Same rows, whatever the caller is — only the expiry and dismissal terms differ between
                // the two endpoints, and neither is in play here.
                Assert.Equal(active, history);
            }

            Assert.Equal(3, (await service.GetHistoryAsync(AdminId, null, null)).Items.Count);
            Assert.Equal(new[] { "Everyone", "Subscribers" },
                (await service.GetHistoryAsync(SubscriberId, null, null)).Items.Select(a => a.Title).OrderBy(t => t).ToArray());
            Assert.Equal("Everyone",
                Assert.Single((await service.GetHistoryAsync(PlainId, null, null)).Items).Title);
        }

        [Fact]
        public async Task History_is_newest_first_and_breaks_a_tie_on_Id_descending()
        {
            // Severity does NOT outrank recency here, unlike /active: a history list is a chronology, and
            // hoisting an old warning to the top of it would misdate the reader's own timeline.
            var (service, db) = Build();
            var sharedTimestamp = DateTime.UtcNow.AddDays(-3);
            var lowerId = Announcement(AnnouncementAudience.Everyone, "tie lower id");
            lowerId.Id = new Guid("00000000-0000-0000-0000-000000000001");
            lowerId.PublishFromUtc = sharedTimestamp;
            var higherId = Announcement(AnnouncementAudience.Everyone, "tie higher id");
            higherId.Id = new Guid("00000000-0000-0000-0000-000000000002");
            higherId.PublishFromUtc = sharedTimestamp;
            var newest = Announcement(AnnouncementAudience.Everyone, "newest");
            newest.PublishFromUtc = DateTime.UtcNow.AddHours(-1);
            newest.Severity = AnnouncementSeverity.Info;
            var oldestWarning = Announcement(AnnouncementAudience.Everyone, "oldest warning");
            oldestWarning.Severity = AnnouncementSeverity.Warning;
            oldestWarning.PublishFromUtc = DateTime.UtcNow.AddDays(-30);
            Seed(db, lowerId, higherId, newest, oldestWarning);

            var titles = (await service.GetHistoryAsync(PlainId, null, null)).Items.Select(a => a.Title).ToArray();

            // The Id tiebreak is what makes paging safe: without a total order, two rows sharing a
            // timestamp can swap places between requests and the cursor then skips or repeats one.
            Assert.Equal(new[] { "newest", "tie higher id", "tie lower id", "oldest warning" }, titles);
        }

        [Fact]
        public async Task Paging_with_take_2_yields_every_row_exactly_once()
        {
            var (service, db) = Build();
            var expected = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var row = Announcement(AnnouncementAudience.Everyone, $"row {i}");
                row.PublishFromUtc = DateTime.UtcNow.AddDays(-i);
                // Every other one expired, and every other one dismissed later on — the page boundaries
                // must not care about either.
                if (i % 2 == 0) row.ExpiresUtc = DateTime.UtcNow.AddDays(-i).AddHours(1);
                Seed(db, row);
                expected.Add(row.Title["en"]);
                if (i == 1) await service.DismissAsync(row.Id, PlainId);
            }

            var seen = new List<string>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await service.GetHistoryAsync(PlainId, 2, cursor);
                Assert.True(page.Items.Count <= 2);
                seen.AddRange(page.Items.Select(a => a.Title));
                cursor = page.NextCursor;
                Assert.True(++pages < 10, "the cursor never reported exhaustion");
            } while (cursor != null);

            // No duplicates, no gaps, and the same order as an unpaged read.
            Assert.Equal(expected, seen);
            Assert.Equal(seen.Count, seen.Distinct().Count());
            // 5 rows at 2 a page: three requests, the last one short and therefore terminal. A cursor that
            // came back non-null on the final page would leave a paging client spinning forever.
            Assert.Equal(3, pages);
        }

        [Fact]
        public async Task A_take_above_the_maximum_is_clamped_rather_than_honoured_or_rejected()
        {
            var (service, db) = Build();
            for (var i = 0; i < 101; i++)
            {
                var row = Announcement(AnnouncementAudience.Everyone, $"row {i}");
                row.PublishFromUtc = DateTime.UtcNow.AddMinutes(-i);
                Seed(db, row);
            }

            // A client asking for 5000 means "as many as you will give me"; a 400 there only teaches it to
            // guess the cap.
            var clamped = await service.GetHistoryAsync(PlainId, 5000, null);

            Assert.Equal(100, clamped.Items.Count);
            Assert.NotNull(clamped.NextCursor);
            // Absent or nonsensical means the default 50 — NOT zero, which to a paging caller is
            // indistinguishable from an empty history.
            Assert.Equal(50, (await service.GetHistoryAsync(PlainId, null, null)).Items.Count);
            Assert.Equal(50, (await service.GetHistoryAsync(PlainId, 0, null)).Items.Count);
            Assert.Equal(50, (await service.GetHistoryAsync(PlainId, -3, null)).Items.Count);
        }

        [Fact]
        public async Task An_unreadable_cursor_is_treated_as_the_first_page_by_the_service()
        {
            // The 400 lives at the HTTP boundary (see AnnouncementsEndpointTests). Below it, garbage in
            // must still mean a well-formed page rather than an exception on a read path.
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.Everyone, "Everyone"));

            Assert.Single((await service.GetHistoryAsync(PlainId, null, "not-a-cursor")).Items);
            Assert.False(AnnouncementHistoryCursor.TryDecode("not-a-cursor", out _, out _));
        }

        [Fact]
        public void A_cursor_round_trips_the_pair_it_encodes()
        {
            var id = Guid.NewGuid();
            var publishedAt = new DateTime(2026, 9, 5, 11, 22, 33, DateTimeKind.Utc);

            var encoded = AnnouncementHistoryCursor.Encode(publishedAt, id);

            // URL-safe: the value travels in a query string, and base64's '+' and '=' only survive a round
            // trip if every hop encodes them correctly.
            Assert.DoesNotContain('+', encoded);
            Assert.DoesNotContain('/', encoded);
            Assert.DoesNotContain('=', encoded);
            Assert.True(AnnouncementHistoryCursor.TryDecode(encoded, out var decodedAt, out var decodedId));
            Assert.Equal(publishedAt, decodedAt);
            Assert.Equal(DateTimeKind.Utc, decodedAt.Kind);
            Assert.Equal(id, decodedId);
        }

        [Fact]
        public async Task An_anonymous_caller_gets_an_empty_history_not_everyones()
        {
            var (service, db) = Build();
            Seed(db, Announcement(AnnouncementAudience.Everyone, "Everyone"));

            Assert.Empty((await service.GetHistoryAsync("", null, null)).Items);
            Assert.Null((await service.GetHistoryAsync("  ", null, null)).NextCursor);
        }

        // ── the reader's language ────────────────────────────────────────────────────

        [Fact]
        public async Task Active_with_lang_pl_returns_the_POLISH_strings()
        {
            var (service, db) = Build();
            var row = Announcement(AnnouncementAudience.Everyone, "ignored");
            row.Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };
            row.BodyMarkdown = new LocalizedText { ["en"] = "Sunday.", ["pl"] = "Niedziela." };
            Seed(db, row);

            var polish = Assert.Single(await service.GetActiveAsync(PlainId, "pl"));

            Assert.Equal("Planowana przerwa", polish.Title);
            Assert.Equal("Niedziela.", polish.BodyMarkdown);

            // …and the same row in English, from the same store.
            var english = Assert.Single(await service.GetActiveAsync(PlainId, "en"));
            Assert.Equal("Planned downtime", english.Title);
        }

        [Fact]
        public async Task Active_with_lang_pl_on_a_LEGACY_row_falls_back_to_English_and_does_not_error()
        {
            // The state every instance is in the moment the migration lands: every row wrapped as English,
            // nothing translated yet. A 404 or an empty modal here would make the deploy visibly break the
            // popup for Polish readers; the English text does not.
            var (service, db) = Build();
            var legacy = Announcement(AnnouncementAudience.Everyone, "ignored");
            legacy.Title = LocalizedText.For("en", "Planned downtime");
            legacy.BodyMarkdown = LocalizedText.For("en", "Sunday.");
            Seed(db, legacy);

            var active = Assert.Single(await service.GetActiveAsync(PlainId, "pl"));

            Assert.Equal("Planned downtime", active.Title);
            Assert.Equal("Sunday.", active.BodyMarkdown);
        }

        [Fact]
        public async Task History_resolves_the_language_the_same_way_as_active()
        {
            var (service, db) = Build();
            var row = Announcement(AnnouncementAudience.Everyone, "ignored");
            row.Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };
            var legacy = Announcement(AnnouncementAudience.Everyone, "ignored");
            legacy.Title = LocalizedText.For("en", "Older notice");
            Seed(db, row, legacy);

            var titles = (await service.GetHistoryAsync(PlainId, null, null, "pl")).Items
                .Select(i => i.Title).OrderBy(t => t, StringComparer.Ordinal).ToArray();

            // Translated where it exists, English where it does not — never blank, never an error.
            Assert.Equal(new[] { "Older notice", "Planowana przerwa" }, titles);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("klingon")]
        public async Task An_absent_or_unsupported_language_serves_the_instance_default(string? requested)
        {
            // A query-string typo must not break a reader's popup, so this falls back rather than 400ing.
            var (service, db) = Build();
            var row = Announcement(AnnouncementAudience.Everyone, "ignored");
            row.Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };
            Seed(db, row);

            Assert.Equal("Planned downtime", Assert.Single(await service.GetActiveAsync(PlainId, requested)).Title);
        }

        [Fact]
        public async Task Moving_the_instance_DefaultLanguage_moves_the_fallback()
        {
            // The setting is load-bearing, not decoration: an instance whose default is Polish must serve
            // Polish to a caller that asked for nothing.
            var (service, db) = Build(f => f.Settings.Model = new MyHubSettingsModel
            {
                SupportedLanguages = new[] { "en", "pl" },
                DefaultLanguage = "pl"
            });
            var row = Announcement(AnnouncementAudience.Everyone, "ignored");
            row.Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };
            Seed(db, row);

            Assert.Equal("Planowana przerwa", Assert.Single(await service.GetActiveAsync(PlainId)).Title);
        }

        [Fact]
        public async Task A_row_with_no_text_at_all_reads_as_empty_rather_than_throwing()
        {
            // Only reachable from a hand-edited jsonb row, but /active is polled by every logged-in user —
            // one such row must not turn the endpoint into a 500 for all of them.
            var (service, db) = Build();
            var blank = Announcement(AnnouncementAudience.Everyone, "ignored");
            blank.Title = new LocalizedText();
            blank.BodyMarkdown = new LocalizedText();
            Seed(db, blank);

            var active = Assert.Single(await service.GetActiveAsync(PlainId, "pl"));

            Assert.Equal(string.Empty, active.Title);
            Assert.Equal(string.Empty, active.BodyMarkdown);
        }

        [Fact]
        public async Task A_blank_translation_posted_by_the_panel_is_stored_as_ABSENT()
        {
            // "Never invent a translation" enforced on the WRITE seam too: an empty Polish box must not be
            // persisted as "" — that would satisfy every later presence check and mark the row translated.
            var (service, _) = Build();

            var created = await service.CreateAsync(new UpsertAnnouncementRequest
            {
                Title = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "   " },
                BodyMarkdown = new LocalizedText { ["en"] = "Sunday.", ["pl"] = "" },
                Audience = AnnouncementAudience.Everyone
            }, AdminId);

            var stored = (await service.GetByIdAsync(created.Announcement!.Id))!;

            Assert.False(stored.Title.ContainsKey("pl"));
            Assert.False(stored.BodyMarkdown.ContainsKey("pl"));
            // …and the reader still gets English rather than a blank modal.
            Assert.Equal("Planned downtime", Assert.Single(await service.GetActiveAsync(PlainId, "pl")).Title);
        }

        // ── admin CRUD ───────────────────────────────────────────────────────────────

        [Fact]
        public async Task Create_stamps_Source_Admin_and_the_calling_admin()
        {
            var (service, _) = Build();

            var result = await service.CreateAsync(new UpsertAnnouncementRequest
            {
                Title = Localized("  Planned downtime  "),
                BodyMarkdown = Localized("Sunday."),
                Kind = AnnouncementKind.Maintenance,
                Audience = AnnouncementAudience.Everyone,
                Severity = AnnouncementSeverity.Warning
            }, AdminId);

            Assert.Equal(AnnouncementWriteOutcome.Ok, result.Outcome);
            Assert.Equal(AnnouncementSource.Admin, result.Announcement!.Source);
            Assert.Equal(AdminId, result.Announcement.CreatedByUserId);
            // Trimmed IN EVERY LANGUAGE — the per-string trim the single-language code did, applied
            // across the map rather than to one value.
            Assert.Equal("Planned downtime", result.Announcement.Title["en"]);
            Assert.Equal("Planned downtime", result.Announcement.Title["pl"]);
            // An absent PublishFromUtc means "now", never default(DateTime) — a 0001-01-01 row would be
            // permanently visible AND sort last.
            Assert.True(result.Announcement.PublishFromUtc > DateTime.UtcNow.AddMinutes(-1));
        }

        [Fact]
        public async Task A_created_announcement_is_immediately_active_for_its_audience()
        {
            var (service, _) = Build();

            await service.CreateAsync(new UpsertAnnouncementRequest
            {
                Title = Localized("Live now"),
                BodyMarkdown = Localized("Body."),
                Audience = AnnouncementAudience.Everyone
            }, AdminId);

            Assert.Equal("Live now", Assert.Single(await service.GetActiveAsync(PlainId)).Title);
        }

        [Fact]
        public async Task A_blank_slug_is_stored_as_null_so_many_rows_can_omit_it()
        {
            // The unique index treats NULLs as distinct but two empty STRINGS as a collision, so a panel
            // that posts "slug": "" on two announcements would 500 on the second without this.
            var (service, _) = Build();

            var first = await service.CreateAsync(Request("First", slug: ""), AdminId);
            var second = await service.CreateAsync(Request("Second", slug: "   "), AdminId);

            Assert.Equal(AnnouncementWriteOutcome.Ok, first.Outcome);
            Assert.Equal(AnnouncementWriteOutcome.Ok, second.Outcome);
            Assert.Null(first.Announcement!.Slug);
            Assert.Null(second.Announcement!.Slug);
        }

        [Fact]
        public async Task A_duplicate_slug_is_refused_rather_than_hitting_the_unique_index()
        {
            var (service, _) = Build();
            await service.CreateAsync(Request("First", slug: "taken"), AdminId);

            var second = await service.CreateAsync(Request("Second", slug: "taken"), AdminId);

            Assert.Equal(AnnouncementWriteOutcome.SlugTaken, second.Outcome);
        }

        [Fact]
        public async Task A_seeded_row_can_be_edited_but_its_slug_is_frozen()
        {
            var (service, db) = Build();
            var seeded = Announcement(AnnouncementAudience.AdminOnly, "Seeded title");
            seeded.Slug = "2026-08-release";
            seeded.Source = AnnouncementSource.Seeded;
            Seed(db, seeded);

            // Editing everything else about it is explicitly allowed.
            var edited = await service.UpdateAsync(seeded.Id, new UpsertAnnouncementRequest
            {
                Slug = "2026-08-release",
                Title = Localized("Reworded by the owner"),
                BodyMarkdown = Localized("Rewritten body."),
                Audience = AnnouncementAudience.Everyone,
                Severity = AnnouncementSeverity.Warning
            }, AdminId);

            Assert.Equal(AnnouncementWriteOutcome.Ok, edited.Outcome);
            Assert.Equal("Reworded by the owner", edited.Announcement!.Title["en"]);
            // Provenance SURVIVES the edit. If an edit flipped Source to Admin, the very next edit could
            // rename the slug and the seeder would re-insert the announcement on the next restart.
            Assert.Equal(AnnouncementSource.Seeded, (await service.GetByIdAsync(seeded.Id))!.Source);
            // …and the editing admin is recorded.
            Assert.Equal(AdminId, (await service.GetByIdAsync(seeded.Id))!.CreatedByUserId);

            var renamed = await service.UpdateAsync(seeded.Id,
                Request("Renamed", slug: "something-else"), AdminId);

            Assert.Equal(AnnouncementWriteOutcome.SlugImmutable, renamed.Outcome);
            // Nothing was written on the way to the refusal.
            Assert.Equal("Reworded by the owner", (await service.GetByIdAsync(seeded.Id))!.Title["en"]);
        }

        [Fact]
        public async Task An_admin_row_may_change_its_slug()
        {
            var (service, _) = Build();
            var created = await service.CreateAsync(Request("Mine", slug: "original"), AdminId);

            var renamed = await service.UpdateAsync(created.Announcement!.Id,
                Request("Mine", slug: "renamed"), AdminId);

            Assert.Equal(AnnouncementWriteOutcome.Ok, renamed.Outcome);
            Assert.Equal("renamed", (await service.GetByIdAsync(created.Announcement.Id))!.Slug);
        }

        [Fact]
        public async Task Updating_or_deleting_something_that_is_gone_is_NotFound()
        {
            var (service, _) = Build();

            Assert.Equal(AnnouncementWriteOutcome.NotFound,
                (await service.UpdateAsync(Guid.NewGuid(), Request("Ghost"), AdminId)).Outcome);
            Assert.False(await service.DeleteAsync(Guid.NewGuid()));
        }

        [Fact]
        public async Task Delete_removes_the_row_and_its_dismissals_but_never_the_seed_log()
        {
            var (service, db) = Build();
            var seeded = Announcement(AnnouncementAudience.Everyone, "Seeded");
            seeded.Slug = "2026-08-release";
            seeded.Source = AnnouncementSource.Seeded;
            Seed(db, seeded);
            db.AnnouncementSeedLog.Add(new AnnouncementSeedLog { Slug = "2026-08-release", SeededAtUtc = DateTime.UtcNow });
            db.SaveChanges();
            await service.DismissAsync(seeded.Id, PlainId);

            Assert.True(await service.DeleteAsync(seeded.Id));

            Assert.Empty(db.Announcements);
            // The log row is what makes the deletion stick across a restart.
            Assert.Single(db.AnnouncementSeedLog);
        }

        [Fact]
        public async Task GetAll_returns_expired_rows_too()
        {
            // The management list is not the reader's feed: an owner has to be able to see and delete a
            // notice that has already lapsed.
            var (service, db) = Build();
            var expired = Announcement(AnnouncementAudience.Everyone, "Expired");
            expired.ExpiresUtc = DateTime.UtcNow.AddDays(-1);
            Seed(db, expired);

            Assert.Single(await service.GetAllAsync());
            Assert.Empty(await service.GetActiveAsync(AdminId));
        }

        // ── helpers ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// The same text in both configured languages. Most of these tests are about audience, paging and
        /// slug rules rather than about translation, so they want a COMPLETE map they can then ignore —
        /// the partly-translated cases are their own group below.
        /// </summary>
        private static LocalizedText Localized(string value)
            => new() { ["en"] = value, ["pl"] = value };

        private static UpsertAnnouncementRequest Request(string title, string? slug = null)
            => new() { Title = Localized(title), BodyMarkdown = Localized("Body."), Slug = slug, Audience = AnnouncementAudience.Everyone };

        private static Announcement Announcement(AnnouncementAudience audience, string title)
            => new()
            {
                Id = Guid.NewGuid(),
                Title = Localized(title),
                BodyMarkdown = Localized("Body."),
                Audience = audience,
                Kind = AnnouncementKind.Release,
                Severity = AnnouncementSeverity.Info,
                Source = AnnouncementSource.Admin,
                PublishFromUtc = DateTime.UtcNow.AddHours(-1),
                CreatedAtUtc = DateTime.UtcNow.AddHours(-1)
            };

        private static void Seed(AppDbContext db, params Announcement[] announcements)
        {
            db.Announcements.AddRange(announcements);
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        private static (IAnnouncementService service, AppDbContext db) Build(Action<Fakes>? configure = null)
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"announcement-service-{Guid.NewGuid():N}")
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics
                    .InMemoryEventId.TransactionIgnoredWarning))
                .Options);

            var fakes = new Fakes();
            fakes.Users.Admins.Add(AdminId);
            fakes.Users.Subscribers.Add(SubscriberId);
            // A one-time buyer: no subscription, one active started entitlement.
            fakes.Entitlements.Owned[BuyerId] = new List<EntitlementInfo>
            {
                new() { AccessFromUtc = DateTime.UtcNow.AddDays(-1), WithdrawnAtUtc = null }
            };
            configure?.Invoke(fakes);

            var service = new AnnouncementService(
                new AnnouncementRepository(db), fakes.Users, fakes.Entitlements, fakes.Settings);
            return (service, db);
        }

        private sealed class Fakes
        {
            public FakeUsers Users { get; } = new();
            public FakeSettings Settings { get; } = new();
            public FakeEntitlements Entitlements { get; } = new();
        }

        /// <summary>
        /// Role/subscription state as SETS of user ids. Only the two members the audience rule reads are
        /// implemented; the rest of IUsersRepository throws, so a future call added to the service shows up
        /// as a loud failure here rather than silently returning a default.
        /// </summary>
        private sealed class FakeUsers : IUsersRepository
        {
            public HashSet<string> Admins { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Subscribers { get; } = new(StringComparer.OrdinalIgnoreCase);

            public Task<bool> IsUserAdmin(string userId) => Task.FromResult(Admins.Contains(userId));
            public Task<bool> IsUserSubscriber(string userId) => Task.FromResult(Subscribers.Contains(userId));

            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }

        /// <summary>
        /// The instance's language configuration. Mutable so a test can narrow the instance to one
        /// language or move the default, which is what the fallback cases turn on.
        /// </summary>
        private sealed class FakeSettings : ISettingsService
        {
            public MyHubSettingsModel Model { get; set; } = new();

            public MyHubSettingsModel Get() => Model;

            public Task Update(MyHubSettingsModel model)
            {
                Model = model;
                return Task.CompletedTask;
            }
        }

        private sealed class FakeEntitlements : IEntitlementRepository
        {
            public Dictionary<string, List<EntitlementInfo>> Owned { get; } = new(StringComparer.OrdinalIgnoreCase);

            public Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId)
                => Task.FromResult<IReadOnlyList<EntitlementInfo>>(
                    Owned.TryGetValue(userId, out var list) ? list : new List<EntitlementInfo>());

            public Task<Guid> AddEntitlement(string userId, ContentTargetType targetType, Guid targetId, string stripePriceId,
                string paymentReference, DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null)
                => throw new NotImplementedException();
            public Task<bool> HasVideoEntitlement(string userId, Guid videoId) => throw new NotImplementedException();
            public Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds) => throw new NotImplementedException();
            public Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId) => throw new NotImplementedException();
            public Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc) => throw new NotImplementedException();
            public Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference) => throw new NotImplementedException();
        }
    }
}
