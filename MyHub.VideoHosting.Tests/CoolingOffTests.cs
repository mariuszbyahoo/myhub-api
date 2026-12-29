using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MyHub.VideoHosting.Services;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// COOLING-OFF part 1 — the server-side enforcement of the statutory withdrawal window for
    /// one-time content purchases. This is a paid-access path, so the two failure modes that matter are
    /// both covered: content opening BEFORE the window closes (a legal defect) and content staying shut
    /// after the buyer has paid and waited (paid-no-access).
    /// </summary>
    public class CoolingOffTests
    {
        private static readonly Guid VideoId = Guid.Parse("cc000000-0000-0000-0000-000000000001");
        private static readonly Guid CollectionId = Guid.Parse("cc000000-0000-0000-0000-000000000002");
        private const string UserId = "buyer-cooling-off";

        // ---------- mode -> AccessFromUtc ----------

        private static readonly DateTime Now = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void DelayedAccess_pushes_access_out_by_the_configured_window()
        {
            Assert.Equal(Now.AddDays(14), CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now));
            Assert.Equal(Now.AddDays(30), CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 30, Now));
        }

        [Theory]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        [InlineData(CoolingOffMode.None)]
        public void Non_delayed_modes_unlock_immediately_whatever_the_window_says(CoolingOffMode mode)
        {
            // The window length is irrelevant outside DelayedAccess — a stale CoolingOffDays must not
            // leak a delay into a mode that promises immediate delivery.
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(mode, 14, Now));
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(mode, 999, Now));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(-14)]
        public void A_nonsensical_window_falls_back_to_the_statutory_default_instead_of_disabling_the_protection(int configured)
        {
            Assert.Equal(14, CoolingOffPolicy.NormalizeDays(configured));
            Assert.Equal(Now.AddDays(14), CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, configured, Now));
        }

        [Fact]
        public void A_buyers_own_waiver_unlocks_immediately_even_on_a_DelayedAccess_instance()
        {
            // KAN-71. The waiver is per-TRANSACTION, not per-instance: art. 16(m) is a trade an individual
            // buyer makes, so it beats the mode. Reading the mode first left a waiving buyer paid-and-shut-
            // out for the full window on a DelayedAccess instance.
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now, waiverAccepted: true));
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 999, Now, waiverAccepted: true));
        }

        [Theory]
        [InlineData(CoolingOffMode.None)]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        public void A_waiver_changes_nothing_in_the_modes_that_already_deliver_immediately(CoolingOffMode mode)
        {
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(mode, 14, Now, waiverAccepted: true));
            Assert.Equal(Now, CoolingOffPolicy.ComputeAccessFromUtc(mode, 14, Now, waiverAccepted: false));
        }

        [Fact]
        public void Without_a_waiver_DelayedAccess_still_holds_the_full_window()
        {
            // The override must not become the default: silence is not consent, and the two-argument
            // overload (every pre-existing caller) has to keep meaning "no waiver given".
            Assert.Equal(Now.AddDays(14), CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now, waiverAccepted: false));
            Assert.Equal(CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now),
                         CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now, waiverAccepted: false));
        }

        [Fact]
        public void A_waived_purchase_can_no_longer_be_withdrawn_from_which_is_what_hides_the_button()
        {
            // The consequence that closes the reported bug end to end: an immediate AccessFromUtc means the
            // window is already elapsed, so the enforcement path refuses a withdraw AND the CanWithdraw hint
            // the SPA gates its button on says false. No frontend change is needed for it.
            var waived = CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now, waiverAccepted: true);
            Assert.Equal(WithdrawalEligibility.WindowElapsed, CoolingOffPolicy.EvaluateWithdrawal(waived, null, Now));
            Assert.False(CoolingOffPolicy.CanWithdraw(waived, null, Now));

            // ...while the buyer who did NOT waive keeps the right.
            var notWaived = CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, Now, waiverAccepted: false);
            Assert.True(CoolingOffPolicy.CanWithdraw(notWaived, null, Now));
        }

        [Fact]
        public void Waiver_evidence_is_recorded_in_every_mode_that_has_a_right_to_give_up()
        {
            // The ACCESS date no longer consults the mode when a waiver is present; the EVIDENCE still
            // does. On a None instance there is no withdrawal right on offer, so a recorded "waiver" would
            // document something that never happened.
            Assert.True(CoolingOffPolicy.RecordsWaiverEvidence(CoolingOffMode.DelayedAccess));
            Assert.True(CoolingOffPolicy.RecordsWaiverEvidence(CoolingOffMode.ImmediateWithWaiver));
            Assert.False(CoolingOffPolicy.RecordsWaiverEvidence(CoolingOffMode.None));
        }

        [Fact]
        public void Withdrawal_is_offered_in_every_mode_except_None()
        {
            // AllowsWithdrawal answers only "does this instance OFFER a window to a NEW buyer" — see the
            // per-entitlement tests below for the question a withdraw button must actually ask.
            Assert.True(CoolingOffPolicy.AllowsWithdrawal(CoolingOffMode.DelayedAccess));
            Assert.True(CoolingOffPolicy.AllowsWithdrawal(CoolingOffMode.ImmediateWithWaiver));
            Assert.False(CoolingOffPolicy.AllowsWithdrawal(CoolingOffMode.None));
        }

        // ---------- the per-entitlement withdrawal rule (KAN-41) ----------

        [Fact]
        public void An_open_window_is_the_only_state_that_can_still_be_withdrawn_from()
        {
            Assert.Equal(WithdrawalEligibility.Eligible,
                CoolingOffPolicy.EvaluateWithdrawal(Now.AddDays(1), withdrawnAtUtc: null, Now));
            Assert.True(CoolingOffPolicy.CanWithdraw(Now.AddDays(1), null, Now));
        }

        [Fact]
        public void A_started_window_is_elapsed_and_the_boundary_instant_belongs_to_the_closed_side()
        {
            Assert.Equal(WithdrawalEligibility.WindowElapsed,
                CoolingOffPolicy.EvaluateWithdrawal(Now.AddSeconds(-1), null, Now));
            // Exactly AT AccessFromUtc access has STARTED, so the purchase is already final — the same
            // >= the resolver opens the content on. An off-by-one here would refund a consumed purchase.
            Assert.Equal(WithdrawalEligibility.WindowElapsed, CoolingOffPolicy.EvaluateWithdrawal(Now, null, Now));
            Assert.False(CoolingOffPolicy.CanWithdraw(Now, null, Now));
        }

        [Fact]
        public void An_already_withdrawn_row_is_never_eligible_even_with_a_window_still_open()
        {
            // Order matters: the double-refund guard has to win over an open window, not the other way
            // round, or a withdrawn purchase inside its window would advertise a second refund.
            Assert.Equal(WithdrawalEligibility.AlreadyWithdrawn,
                CoolingOffPolicy.EvaluateWithdrawal(Now.AddDays(1), Now.AddHours(-1), Now));
            Assert.False(CoolingOffPolicy.CanWithdraw(Now.AddDays(1), Now.AddHours(-1), Now));
        }

        [Fact]
        public void A_NULL_AccessFromUtc_fails_closed_rather_than_advertising_a_refund()
        {
            Assert.Equal(WithdrawalEligibility.WindowUnknown,
                CoolingOffPolicy.EvaluateWithdrawal(accessFromUtc: null, withdrawnAtUtc: null, Now));
            Assert.False(CoolingOffPolicy.CanWithdraw(null, null, Now));
        }

        [Theory]
        [InlineData(CoolingOffMode.None)]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        [InlineData(CoolingOffMode.DelayedAccess)]
        public void The_rule_never_consults_the_instance_mode(CoolingOffMode modeNow)
        {
            // THE POINT OF KAN-41, stated as a signature property: EvaluateWithdrawal takes no mode, so a
            // creator switching the instance cannot change the answer for a purchase already made. On a
            // None instance AllowsWithdrawal is false while this row's right is very much alive — the
            // divergence the SPA used to resolve the wrong way by hiding the button.
            var soldUnderDelayedAccess = CoolingOffPolicy.ComputeAccessFromUtc(
                CoolingOffMode.DelayedAccess, 14, Now.AddDays(-2));

            Assert.True(CoolingOffPolicy.CanWithdraw(soldUnderDelayedAccess, null, Now));
            Assert.Equal(modeNow != CoolingOffMode.None, CoolingOffPolicy.AllowsWithdrawal(modeNow));
        }

        // ---------- settings: defaults, persistence, contract ----------

        [Fact]
        public void Cooling_off_is_opt_in_so_the_default_mode_is_None()
        {
            var model = new MyHubSettingsModel();
            Assert.Equal(CoolingOffMode.None, model.CoolingOffMode);
            // Pins the DTO-side literal to the Contracts-side constant: the two live in different
            // projects (Contracts references DTOs, not the reverse) and must not drift apart.
            Assert.Equal(CoolingOffPolicy.DefaultCoolingOffDays, model.CoolingOffDays);
        }

        [Fact]
        public void An_instance_that_never_configured_cooling_off_deserializes_to_the_opt_in_default()
        {
            // The real upgrade path: a settings row written before this feature existed has no
            // cooling-off keys at all. Missing must mean None — an instance that never opted in must not
            // start withholding paid content — while the WINDOW still normalises to the statutory 14, so
            // turning a mode on later needs no second edit.
            var legacy = JsonSerializer.Deserialize<MyHubSettingsModel>(
                "{\"calendlyEnabled\":true,\"commentsEnabled\":false}", SettingsJson.Options)!;
            Assert.Equal(CoolingOffMode.None, legacy.CoolingOffMode);
            Assert.Equal(14, legacy.CoolingOffDays);
        }

        [Fact]
        public void Mode_round_trips_through_the_settings_json_as_a_name()
        {
            var json = JsonSerializer.Serialize(
                new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.ImmediateWithWaiver, CoolingOffDays = 7 },
                SettingsJson.Options);
            // Stored as a NAME so reordering the enum can never silently repoint an instance at another mode.
            Assert.Contains("ImmediateWithWaiver", json);
            var back = JsonSerializer.Deserialize<MyHubSettingsModel>(json, SettingsJson.Options)!;
            Assert.Equal(CoolingOffMode.ImmediateWithWaiver, back.CoolingOffMode);
            Assert.Equal(7, back.CoolingOffDays);
        }

        [Fact]
        public async Task Admin_edit_of_the_mode_survives_a_round_trip_through_the_settings_service()
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var svc = new SettingsService(db, new MemoryCache(new MemoryCacheOptions()));

            Assert.Equal(CoolingOffMode.None, svc.Get().CoolingOffMode);          // default, no row yet
            await svc.Update(new MyHubSettingsModel { CoolingOffMode = CoolingOffMode.DelayedAccess, CoolingOffDays = 30 });

            Assert.Equal(CoolingOffMode.DelayedAccess, svc.Get().CoolingOffMode); // cache invalidated -> live
            Assert.Equal(30, svc.Get().CoolingOffDays);
        }

        // ---------- resolver: date + withdrawn conditions ----------

        private static AppDbContext NewContext()
        {
            var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = VideoId,
                Name = "Gated video",
                Description = "d",
                Length = "00:00:05",
                ThumbnailName = "t.jpg",
                BlobUrl = "",
                CreatedOn = DateTimeOffset.UtcNow,
                CollectionId = CollectionId,
                IsPublic = false
            });
            ctx.SaveChanges();
            return ctx;
        }

        private static Entitlement Grant(AppDbContext ctx, ContentTargetType targetType, Guid targetId,
            DateTime? accessFrom, DateTime? withdrawnAt = null)
        {
            var dao = new Entitlement
            {
                Id = Guid.NewGuid(),
                UserId = UserId,
                TargetType = targetType,
                TargetId = targetId,
                StripePriceId = "price_x",
                PaymentReference = "pi_x",
                GrantedAtUtc = DateTime.UtcNow,
                AccessFromUtc = accessFrom,
                WithdrawnAtUtc = withdrawnAt
            };
            ctx.Entitlements.Add(dao);
            ctx.SaveChanges();
            return dao;
        }

        [Fact]
        public async Task A_grant_still_inside_the_cooling_off_window_does_NOT_open_the_content()
        {
            var ctx = NewContext();
            Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddDays(14)); // DelayedAccess purchase, today
            Assert.False(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task The_same_grant_opens_the_content_once_the_window_has_closed()
        {
            var ctx = NewContext();
            Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddSeconds(-1)); // window just elapsed
            Assert.True(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task A_withdrawn_grant_stops_opening_the_content_even_though_its_window_closed()
        {
            var ctx = NewContext();
            Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddDays(-30), withdrawnAt: DateTime.UtcNow.AddDays(-1));
            Assert.False(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task A_null_AccessFromUtc_is_treated_as_not_yet_accessible()
        {
            // Unreachable in practice (the migration backfilled every row, AddEntitlement always writes
            // it) — pinned so a future writer that forgets the date fails CLOSED rather than handing out
            // access that was supposed to be delayed.
            var ctx = NewContext();
            Grant(ctx, ContentTargetType.Video, VideoId, accessFrom: null);
            Assert.False(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task The_date_and_withdrawn_conditions_apply_to_COLLECTION_entitlements_too()
        {
            // The collection path is a second, separate query — a fix applied only to the per-video one
            // would leave a collection purchase unlocking its videos during the cooling-off window.
            var pending = NewContext();
            Grant(pending, ContentTargetType.Collection, CollectionId, DateTime.UtcNow.AddDays(14));
            Assert.False(await new EntitlementRepository(pending).HasVideoEntitlement(UserId, VideoId));

            var withdrawn = NewContext();
            Grant(withdrawn, ContentTargetType.Collection, CollectionId, DateTime.UtcNow.AddDays(-30), withdrawnAt: DateTime.UtcNow);
            Assert.False(await new EntitlementRepository(withdrawn).HasVideoEntitlement(UserId, VideoId));

            var live = NewContext();
            Grant(live, ContentTargetType.Collection, CollectionId, DateTime.UtcNow.AddDays(-30));
            Assert.True(await new EntitlementRepository(live).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task A_withdrawn_grant_does_not_block_a_later_re_purchase_from_granting_access()
        {
            // History preserved + one ACTIVE row: the buyer withdrew, then bought again. The dead row
            // must not shadow the live one, or the re-purchase is money taken for nothing.
            var ctx = NewContext();
            Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddDays(-60), withdrawnAt: DateTime.UtcNow.AddDays(-50));
            Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddDays(-1));

            Assert.True(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        // ---------- the repository writes what the policy computed ----------

        [Fact]
        public async Task AddEntitlement_persists_the_computed_access_date_and_no_waiver_by_default()
        {
            var ctx = NewContext();
            var repo = new EntitlementRepository(ctx);
            var accessFrom = CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.DelayedAccess, 14, DateTime.UtcNow);

            var id = await repo.AddEntitlement(UserId, ContentTargetType.Video, VideoId, "price_x", "pi_x", accessFrom);

            var row = await ctx.Entitlements.SingleAsync(e => e.Id == id);
            Assert.Equal(accessFrom, row.AccessFromUtc);
            Assert.Null(row.WithdrawnAtUtc);        // born active
            Assert.Null(row.ConsentRecordedUtc);    // silence is not consent
            Assert.Null(row.WaiverVersion);
            // ...and it is genuinely not accessible yet.
            Assert.False(await repo.HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task AddEntitlement_records_waiver_consent_evidence_when_the_buyer_waived()
        {
            var ctx = NewContext();
            var repo = new EntitlementRepository(ctx);
            var consentAt = DateTime.UtcNow;
            var accessFrom = CoolingOffPolicy.ComputeAccessFromUtc(CoolingOffMode.ImmediateWithWaiver, 14, consentAt);

            var id = await repo.AddEntitlement(UserId, ContentTargetType.Video, VideoId, "price_x", "pi_x",
                accessFrom, consentAt, CoolingOffPolicy.CurrentWaiverVersion);

            var row = await ctx.Entitlements.SingleAsync(e => e.Id == id);
            Assert.Equal(consentAt, row.ConsentRecordedUtc);
            Assert.Equal(CoolingOffPolicy.CurrentWaiverVersion, row.WaiverVersion);
            Assert.Equal(accessFrom, row.AccessFromUtc);
            // A waiver means immediate delivery — the content opens right away.
            Assert.True(await repo.HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task GetUserEntitlements_surfaces_pending_and_withdrawn_grants_with_their_dates()
        {
            // The owned-content view is history, not an access decision: a pending purchase must be
            // visible (so the UI can say "unlocks on ...") and so must a withdrawn one.
            var ctx = NewContext();
            var pendingFrom = DateTime.UtcNow.AddDays(14);
            var withdrawnAt = DateTime.UtcNow.AddDays(-1);
            Grant(ctx, ContentTargetType.Video, VideoId, pendingFrom);
            Grant(ctx, ContentTargetType.Collection, CollectionId, DateTime.UtcNow.AddDays(-30), withdrawnAt);

            var owned = await new EntitlementRepository(ctx).GetUserEntitlements(UserId);

            Assert.Equal(2, owned.Count);
            Assert.Equal(pendingFrom, owned.Single(e => e.TargetType == ContentTargetType.Video).AccessFromUtc);
            Assert.Equal(withdrawnAt, owned.Single(e => e.TargetType == ContentTargetType.Collection).WithdrawnAtUtc);
        }

        [Fact]
        public async Task GetUserEntitlements_reports_CanWithdraw_per_row_even_on_a_None_instance()
        {
            // KAN-41. The instance is imagined switched to None — AllowsWithdrawal(None) is false, which is
            // what the SPA used to hide the withdraw button on. The buyer below is still inside a window
            // they bought under DelayedAccess, so their right is alive and the API would honour it; the
            // per-row hint must say so. The repository never reads a mode at all, which is the fix.
            Assert.False(CoolingOffPolicy.AllowsWithdrawal(CoolingOffMode.None));

            var ctx = NewContext();
            var stillOpen = Grant(ctx, ContentTargetType.Video, VideoId, DateTime.UtcNow.AddDays(12));
            var elapsed = Grant(ctx, ContentTargetType.Collection, CollectionId, DateTime.UtcNow.AddDays(-30));
            var withdrawn = Grant(ctx, ContentTargetType.Collection, Guid.NewGuid(), DateTime.UtcNow.AddDays(12),
                withdrawnAt: DateTime.UtcNow.AddHours(-1));

            var owned = await new EntitlementRepository(ctx).GetUserEntitlements(UserId);

            Assert.True(owned.Single(e => e.Id == stillOpen.Id).CanWithdraw);
            Assert.False(owned.Single(e => e.Id == elapsed.Id).CanWithdraw);
            // Withdrawn while its window was still running: the history row stays visible, but offering a
            // second withdraw on it would offer a second refund.
            Assert.False(owned.Single(e => e.Id == withdrawn.Id).CanWithdraw);
        }

        [Fact]
        public void The_owned_content_DTO_ships_canWithdraw_and_still_no_server_only_field()
        {
            // Pins the wire contract the frontend follow-up codes against: camelCase `canWithdraw`, a
            // plain bool. Also re-pins KAN-28's rule — PaymentReference (and the waiver evidence) are
            // server-only and must not ride along just because a new field was added next to them.
            var json = JsonSerializer.Serialize(
                new EntitlementInfo { Id = Guid.NewGuid(), AccessFromUtc = DateTime.UtcNow.AddDays(3) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Contains("\"canWithdraw\":true", json);
            Assert.DoesNotContain("aymentReference", json);
            Assert.DoesNotContain("aiver", json);
            Assert.DoesNotContain("onsentRecorded", json);

            // Derived, not stored: there is no setter for a caller (or a mapper) to disagree with the rule
            // through, so the DTO cannot be made to claim a right the endpoint would refuse.
            Assert.Null(typeof(EntitlementInfo).GetProperty(nameof(EntitlementInfo.CanWithdraw))!.SetMethod);
        }
    }
}
