using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    /// <summary>
    /// COOLING-OFF part 2 — withdrawing from a ONE-TIME content purchase (POST /Users/OrderCancellation
    /// with an entitlementId), i.e. the rebuild of the endpoint that used to answer a one-time buyer
    /// with a 500 (BUG-ORDERCANCEL-500: Hangfire Delete(null HangfireJobId) on a subscription-shaped path).
    /// <para>
    /// The failure modes worth pinning are all about MONEY and ACCESS being consistent: refunding the
    /// wrong payment, refunding twice, revoking access without refunding, and refusing with a 500 that a
    /// client cannot act on. Every test below covers one of those.
    /// </para>
    /// The instance mode is still set EXPLICITLY everywhere, but since KAN-40 it is set to prove the
    /// OPPOSITE of what it used to: the service no longer consults it, so a withdraw must come out the
    /// same whatever the instance happens to be configured to when the request arrives. What decides the
    /// right is the entitlement's own AccessFromUtc — the window THIS purchase was sold with.
    /// </summary>
    public class WithdrawalTests
    {
        private const string UserId = "buyer-withdraw";
        private static readonly Guid VideoId = Guid.Parse("dd000000-0000-0000-0000-000000000001");
        private const string PaymentRef = "pi_the_specific_one";

        // ---------- harness ----------

        private static AppDbContext NewContext()
        {
            var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            // The purchased video has to EXIST for HasVideoEntitlement to mean anything — it resolves the
            // video first and denies on a missing one, so without this row the access assertions below
            // would pass for the wrong reason.
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = VideoId,
                Name = "Purchased video",
                Description = "d",
                Length = "00:00:05",
                ThumbnailName = "t.jpg",
                BlobUrl = "",
                CreatedOn = DateTimeOffset.UtcNow,
                CollectionId = null,
                IsPublic = false
            });
            ctx.SaveChanges();
            return ctx;
        }

        private static Entitlement Grant(AppDbContext ctx, DateTime? accessFrom, DateTime? withdrawnAt = null,
            string userId = UserId, string paymentReference = PaymentRef)
        {
            var dao = new Entitlement
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TargetType = ContentTargetType.Video,
                TargetId = VideoId,
                StripePriceId = "price_x",
                PaymentReference = paymentReference,
                GrantedAtUtc = DateTime.UtcNow,
                AccessFromUtc = accessFrom,
                WithdrawnAtUtc = withdrawnAt
            };
            ctx.Entitlements.Add(dao);
            ctx.SaveChanges();
            return dao;
        }

        private static WithdrawalService NewService(AppDbContext ctx, FakeCheckout checkout,
            CoolingOffMode mode = CoolingOffMode.DelayedAccess) =>
            new(new EntitlementRepository(ctx), new StubSettings(mode), checkout,
                NullLogger<WithdrawalService>.Instance);

        /// <summary>An OPEN cooling-off window: access has not started yet.</summary>
        private static DateTime InsideWindow => DateTime.UtcNow.AddDays(10);

        // ---------- happy path ----------

        [Fact]
        public async Task In_window_withdraw_refunds_THIS_payment_and_revokes_access()
        {
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow);
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.True(result.Succeeded);
            Assert.Equal(WithdrawalCodes.Withdrawn, result.Code);
            // The SPECIFIC payment recorded on the row — never "the customer's latest payment", which for
            // a buyer with several purchases would return the wrong money.
            Assert.Equal(PaymentRef, checkout.LastRefundedReference);
            Assert.Null(checkout.LastRefundedUserId);

            var stored = await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id);
            Assert.NotNull(stored.WithdrawnAtUtc);
            Assert.Equal(result.WithdrawnAtUtc, stored.WithdrawnAtUtc);
            // Revoked, not deleted: the purchase history has to survive the withdrawal.
            Assert.False(await new EntitlementRepository(ctx).HasVideoEntitlement(UserId, VideoId));
        }

        [Fact]
        public async Task The_JWT_upper_cased_user_id_still_matches_the_lowercase_stored_owner()
        {
            // JwtGenerator UPPER-cases `nameid` while Entitlement.UserId holds the lowercase
            // AspNetUsers.Id. A case-sensitive compare would refuse every buyer their own withdrawal.
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow, userId: "abc-123-buyer");
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase("ABC-123-BUYER", grant.Id);

            Assert.True(result.Succeeded);
        }

        // ---------- refusals: each one a NAMED outcome, never a 500 ----------

        [Fact]
        public async Task A_window_that_already_closed_refuses_and_refunds_nothing()
        {
            var ctx = NewContext();
            var grant = Grant(ctx, DateTime.UtcNow.AddSeconds(-1)); // access started a moment ago
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.False(result.Succeeded);
            Assert.Equal(WithdrawalCodes.WindowElapsed, result.Code);
            Assert.Null(checkout.LastRefundedReference);
            Assert.Null((await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        [Fact]
        public async Task A_NULL_AccessFromUtc_fails_CLOSED_rather_than_guessing_the_window()
        {
            // Mirrors the resolver's NULL handling. An unearned refund is not recoverable, so an
            // unestablishable window must refuse.
            var ctx = NewContext();
            var grant = Grant(ctx, accessFrom: null);
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.Equal(WithdrawalOutcome.WindowElapsed, result.Outcome);
            Assert.Null(checkout.LastRefundedReference);
        }

        [Theory]
        [InlineData(CoolingOffMode.DelayedAccess)]
        [InlineData(CoolingOffMode.None)]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        public async Task An_unknown_entitlement_is_refused_as_not_found_in_every_mode(CoolingOffMode mode)
        {
            // Under the old mode gate a bogus id answered "not offered" on a None instance, because the
            // gate ran before the lookup. With the gate gone the answer is the same in every mode, and it
            // is the one the contract promises: 404 entitlement_not_found.
            var ctx = NewContext();
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout, mode).WithdrawFromPurchase(UserId, Guid.NewGuid());

            Assert.Equal(WithdrawalOutcome.EntitlementNotFound, result.Outcome);
            Assert.Null(checkout.LastRefundedReference);
        }

        [Fact]
        public async Task Someone_elses_entitlement_is_indistinguishable_from_a_missing_one_and_is_never_refunded()
        {
            // The IDOR case with financial impact: the id is real, but it is not the caller's.
            var ctx = NewContext();
            var strangers = Grant(ctx, InsideWindow, userId: "another-buyer", paymentReference: "pi_not_yours");
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, strangers.Id);

            Assert.Equal(WithdrawalOutcome.EntitlementNotFound, result.Outcome);
            Assert.Null(checkout.LastRefundedReference);
            Assert.Null((await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == strangers.Id)).WithdrawnAtUtc);
        }

        [Fact]
        public async Task An_already_withdrawn_entitlement_is_refused_instead_of_refunded_a_second_time()
        {
            var ctx = NewContext();
            var withdrawnAt = DateTime.UtcNow.AddHours(-2);
            var grant = Grant(ctx, InsideWindow, withdrawnAt: withdrawnAt);
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.Equal(WithdrawalOutcome.AlreadyWithdrawn, result.Outcome);
            Assert.Null(checkout.LastRefundedReference);           // <- the double-refund guard
            // The ORIGINAL timestamp survives; a retry must not restamp it.
            Assert.Equal(withdrawnAt, (await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        [Theory]
        [InlineData(CoolingOffMode.None)]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        public async Task A_purchase_made_under_a_mode_without_a_window_is_refused_on_the_merits(CoolingOffMode mode)
        {
            // KAN-40 rewrote WHY these refuse. The instance mode is no longer consulted; what refuses
            // them is that CoolingOffPolicy.ComputeAccessFromUtc hands a non-DelayedAccess purchase an
            // AccessFromUtc of "now", so by the time a withdraw arrives the window has already closed.
            // The entitlement is therefore built the way the webhook would build it under `mode`, rather
            // than being handed an artificial future date the mode gate would previously have caught.
            var ctx = NewContext();
            var purchasedAtUtc = DateTime.UtcNow.AddMinutes(-5);
            var accessFrom = CoolingOffPolicy.ComputeAccessFromUtc(mode, coolingOffDays: 14, purchasedAtUtc);
            Assert.Equal(purchasedAtUtc, accessFrom);   // pins the premise this test rests on
            var grant = Grant(ctx, accessFrom);
            var checkout = new FakeCheckout(refundSucceeds: true);

            var result = await NewService(ctx, checkout, mode).WithdrawFromPurchase(UserId, grant.Id);

            // WindowElapsed, NOT WithdrawalNotOffered — the refusal is now a property of the purchase.
            Assert.Equal(WithdrawalOutcome.WindowElapsed, result.Outcome);
            Assert.Equal(WithdrawalCodes.WindowElapsed, result.Code);
            Assert.Null(checkout.LastRefundedReference);
            Assert.Null((await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        [Theory]
        [InlineData(CoolingOffMode.None)]
        [InlineData(CoolingOffMode.ImmediateWithWaiver)]
        [InlineData(CoolingOffMode.DelayedAccess)]
        public async Task Switching_the_instance_mode_does_NOT_revoke_a_window_a_buyer_already_bought_into(CoolingOffMode modeNow)
        {
            // THE REGRESSION THIS TICKET EXISTS FOR (KAN-40). The purchase was made while the instance
            // ran DelayedAccess: the buyer was shown, and the row records, a 14-day delayed unlock with a
            // right to withdraw. The creator then switches the instance to None — legitimate, e.g. they
            // stopped selling to EU consumers. That must not reach back and cancel a promise already
            // made: this buyer's money is spent and their content is still locked until AccessFromUtc,
            // so taking the exit away would leave them paid-and-trapped.
            var ctx = NewContext();
            var accessFrom = CoolingOffPolicy.ComputeAccessFromUtc(
                CoolingOffMode.DelayedAccess, coolingOffDays: 14, DateTime.UtcNow.AddDays(-2));
            var grant = Grant(ctx, accessFrom);          // sold under DelayedAccess, 12 days still to run
            var checkout = new FakeCheckout(refundSucceeds: true);

            // ...and the withdraw is served by an instance whose CURRENT mode is whatever `modeNow` says.
            var result = await NewService(ctx, checkout, modeNow).WithdrawFromPurchase(UserId, grant.Id);

            Assert.True(result.Succeeded);
            Assert.Equal(WithdrawalCodes.Withdrawn, result.Code);
            Assert.Equal(PaymentRef, checkout.LastRefundedReference);
            Assert.NotNull((await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        // ---------- the hint the SPA gates on, and the decision, are ONE rule (KAN-41) ----------

        [Theory]
        // inside its window, active — the affordance shows AND the withdraw goes through
        [InlineData(10, false, true)]
        // access already started — hidden, and refused if asked for anyway
        [InlineData(-1, false, false)]
        // withdrawn while its window was still running — hidden, and refused (no second refund)
        [InlineData(10, true, false)]
        // NULL AccessFromUtc — both sides fail closed
        [InlineData(null, false, false)]
        public async Task The_CanWithdraw_hint_agrees_with_what_this_service_actually_does(
            int? accessFromOffsetDays, bool alreadyWithdrawn, bool expected)
        {
            // The acceptance criterion "the rule lives in exactly one place" is only worth anything if
            // something checks the two READERS of it agree. The instance is deliberately set to None, the
            // configuration that used to make the SPA hide a button the API would have honoured: with the
            // rule shared, hint and decision come out identical whatever the mode says.
            var ctx = NewContext();
            var grant = Grant(ctx,
                accessFrom: accessFromOffsetDays.HasValue ? DateTime.UtcNow.AddDays(accessFromOffsetDays.Value) : null,
                withdrawnAt: alreadyWithdrawn ? DateTime.UtcNow.AddHours(-1) : (DateTime?)null);

            // What GET /Entitlements/mine would tell the SPA...
            var hint = (await new EntitlementRepository(ctx).GetUserEntitlements(UserId))
                .Single(e => e.Id == grant.Id).CanWithdraw;
            // ...and what POST /Users/OrderCancellation actually does with the same row.
            var result = await NewService(ctx, new FakeCheckout(refundSucceeds: true), CoolingOffMode.None)
                .WithdrawFromPurchase(UserId, grant.Id);

            Assert.Equal(expected, hint);
            Assert.Equal(hint, result.Succeeded);
        }

        // ---------- atomicity ----------

        [Fact]
        public async Task A_FAILED_refund_leaves_the_entitlement_ACTIVE()
        {
            // The rule that protects the buyer: no money back => no access taken away. A withdraw that
            // revoked access on a failed refund would leave them paid-and-locked-out.
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow);
            var checkout = new FakeCheckout(refundSucceeds: false);

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.Equal(WithdrawalOutcome.RefundFailed, result.Outcome);
            Assert.Equal(PaymentRef, checkout.LastRefundedReference);   // it was attempted...
            Assert.Null(result.WithdrawnAtUtc);
            var stored = await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id);
            Assert.Null(stored.WithdrawnAtUtc);                          // ...and nothing was revoked
        }

        [Fact]
        public async Task A_refund_event_that_marked_the_row_first_still_reports_the_withdrawal_as_done()
        {
            // The refund's charge.refunded webhook can withdraw the entitlement before this service
            // reaches its own mark. One refund, one withdrawn row: that is success, with the webhook's
            // timestamp, not a conflict.
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow);
            var webhookMark = DateTime.UtcNow.AddSeconds(-1);
            var checkout = new FakeCheckout(refundSucceeds: true,
                onRefund: () => new EntitlementRepository(ctx).MarkWithdrawn(grant.Id, webhookMark));

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.True(result.Succeeded);
            Assert.Equal(WithdrawalOutcome.Withdrawn, result.Outcome);
            Assert.Equal(webhookMark, result.WithdrawnAtUtc);
            Assert.Equal(webhookMark, (await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        [Fact]
        public async Task A_row_that_vanished_after_its_refund_is_still_reported_as_a_conflict()
        {
            // The mark fails and the row is gone: nothing proves the withdrawal happened, so the
            // conflict (and its duplicate-refund error) stays.
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow);
            var checkout = new FakeCheckout(refundSucceeds: true, onRefund: () =>
            {
                ctx.Entitlements.Remove(grant);
                return ctx.SaveChangesAsync();
            });

            var result = await NewService(ctx, checkout).WithdrawFromPurchase(UserId, grant.Id);

            Assert.False(result.Succeeded);
            Assert.Equal(WithdrawalOutcome.AlreadyWithdrawn, result.Outcome);
            Assert.Null(result.WithdrawnAtUtc);
        }

        [Fact]
        public async Task MarkWithdrawn_refuses_to_restamp_an_already_withdrawn_row()
        {
            // The repository-level half of the double-refund guard: the conditional write is what makes
            // the loser of a concurrent withdraw fail instead of overwriting the winner's timestamp.
            var ctx = NewContext();
            var first = DateTime.UtcNow.AddHours(-3);
            var grant = Grant(ctx, InsideWindow, withdrawnAt: first);

            Assert.False(await new EntitlementRepository(ctx).MarkWithdrawn(grant.Id, DateTime.UtcNow));
            Assert.Equal(first, (await ctx.Entitlements.AsNoTracking().SingleAsync(e => e.Id == grant.Id)).WithdrawnAtUtc);
        }

        // ---------- re-purchase after withdrawal ----------

        [Fact]
        public async Task After_a_withdrawal_the_same_target_can_be_bought_again()
        {
            // The filtered unique index pins "one ACTIVE entitlement per user/target" (filter:
            // WithdrawnAtUtc IS NULL), so a withdrawn row must not block a fresh purchase of the same
            // video — a withdrawal is not a ban.
            var ctx = NewContext();
            var grant = Grant(ctx, InsideWindow);
            var repo = new EntitlementRepository(ctx);
            await NewService(ctx, new FakeCheckout(refundSucceeds: true)).WithdrawFromPurchase(UserId, grant.Id);

            var second = await repo.AddEntitlement(UserId, ContentTargetType.Video, VideoId, "price_x",
                "pi_second_purchase", DateTime.UtcNow.AddSeconds(-1));

            Assert.NotEqual(Guid.Empty, second);
            Assert.Equal(2, await ctx.Entitlements.CountAsync(e => e.TargetId == VideoId));
            // The withdrawn row does not resurrect; the NEW, started one is what opens the content.
            Assert.True(await repo.HasVideoEntitlement(UserId, VideoId));
        }

        // ---------- the endpoint: status codes + machine-readable codes, never a 500 ----------

        [Theory]
        [InlineData(WithdrawalOutcome.Withdrawn, StatusCodes.Status200OK, WithdrawalCodes.Withdrawn)]
        [InlineData(WithdrawalOutcome.EntitlementNotFound, StatusCodes.Status404NotFound, WithdrawalCodes.EntitlementNotFound)]
        [InlineData(WithdrawalOutcome.AlreadyWithdrawn, StatusCodes.Status409Conflict, WithdrawalCodes.AlreadyWithdrawn)]
        [InlineData(WithdrawalOutcome.WindowElapsed, StatusCodes.Status409Conflict, WithdrawalCodes.WindowElapsed)]
        // WithdrawalNotOffered is unreachable from the service since KAN-40, but the CONTRACT is not
        // retired: the SPA (KAN-29) branches on `withdrawal_not_offered`, so the mapping must keep
        // answering 409 rather than falling through to a generic code.
        [InlineData(WithdrawalOutcome.WithdrawalNotOffered, StatusCodes.Status409Conflict, WithdrawalCodes.WithdrawalNotOffered)]
        [InlineData(WithdrawalOutcome.RefundFailed, StatusCodes.Status502BadGateway, WithdrawalCodes.RefundFailed)]
        public async Task Every_withdraw_outcome_maps_to_its_own_status_and_code(WithdrawalOutcome outcome, int expectedStatus, string expectedCode)
        {
            var entitlementId = Guid.NewGuid();
            var controller = NewController(new StubWithdrawal(outcome, entitlementId));

            var response = await controller.OrderCancellation(new OrderCancellationRequestDto { EntitlementId = entitlementId });

            var (status, body) = Unwrap(response);
            Assert.Equal(expectedStatus, status);
            Assert.Equal(expectedCode, body.Code);
            Assert.Equal(outcome == WithdrawalOutcome.Withdrawn, body.Success);
            Assert.Equal(entitlementId, body.EntitlementId);
        }

        [Fact]
        public async Task A_one_time_buyer_no_longer_falls_into_the_subscription_path_that_threw()
        {
            // BUG-ORDERCANCEL-500 end to end: with an entitlementId the request never reaches
            // DeleteBackgroundJobForUser, whose Hangfire Delete(null) is what produced the 500.
            var users = new ThrowingUsersService();
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), users);

            var response = await controller.OrderCancellation(new OrderCancellationRequestDto { EntitlementId = Guid.NewGuid() });

            Assert.Equal(StatusCodes.Status200OK, Unwrap(response).Status);
            Assert.False(users.Touched);
        }

        [Fact]
        public async Task A_subscription_cancellation_with_no_pending_order_is_a_409_not_a_500()
        {
            // The same crash from the other direction: no body => the subscription path, and a user with
            // no HangfireJobId used to reach Hangfire's Delete(null). It is a refusal, so say so.
            var users = new ThrowingUsersService { User = NewUser(hangfireJobId: null) };
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), users);

            var response = await controller.OrderCancellation(request: null);

            var (status, body) = Unwrap(response);
            Assert.Equal(StatusCodes.Status409Conflict, status);
            Assert.Equal("no_pending_order", body.Code);
            Assert.False(body.Success);
            Assert.False(users.Touched);   // never attempted the null-job delete
        }

        [Fact]
        public async Task A_subscription_cancellation_whose_refund_fails_reports_502_and_leaves_the_dates_alone()
        {
            // The old contract (`res && refundRes`) could not say WHICH leg failed. Now a failed refund
            // is decisive: the dates are not reset, so the cancellation stays retryable.
            var users = new ThrowingUsersService { User = NewUser(hangfireJobId: "job_1"), AllowJobDelete = true };
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), users,
                new FakeCheckout(refundSucceeds: false));

            var response = await controller.OrderCancellation(request: null);

            var (status, body) = Unwrap(response);
            Assert.Equal(StatusCodes.Status502BadGateway, status);
            Assert.Equal("refund_failed", body.Code);
            Assert.False(users.DatesReset);
        }

        [Fact]
        public async Task A_pending_subscription_order_still_cancels_exactly_as_before()
        {
            // Backwards compatibility: the pre-existing bodyless call keeps its mechanics — delete the
            // deferred-subscription job, refund, reset the dates — and now gets a 200 with a code.
            var users = new ThrowingUsersService { User = NewUser(hangfireJobId: "job_1"), AllowJobDelete = true };
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), users,
                new FakeCheckout(refundSucceeds: true));

            var response = await controller.OrderCancellation(request: null);

            var (status, body) = Unwrap(response);
            Assert.Equal(StatusCodes.Status200OK, status);
            Assert.Equal("order_cancelled", body.Code);
            Assert.True(body.Success);
            Assert.True(users.JobDeleted);
            Assert.True(users.DatesReset);
        }

        [Fact]
        public async Task An_unauthenticated_principal_is_401_on_both_paths()
        {
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), userId: null);

            var withId = await controller.OrderCancellation(new OrderCancellationRequestDto { EntitlementId = Guid.NewGuid() });
            var withoutId = await controller.OrderCancellation(request: null);

            Assert.Equal(StatusCodes.Status401Unauthorized, Unwrap(withId).Status);
            Assert.Equal(StatusCodes.Status401Unauthorized, Unwrap(withoutId).Status);
        }

        [Fact]
        public async Task An_empty_entitlement_id_routes_to_the_subscription_path_rather_than_withdrawing_nothing()
        {
            // Guid.Empty is what a half-filled client body sends; treating it as "an entitlement" would
            // ask the service to withdraw from a row that cannot exist.
            var users = new ThrowingUsersService { User = NewUser(hangfireJobId: null) };
            var controller = NewController(new StubWithdrawal(WithdrawalOutcome.Withdrawn, Guid.NewGuid()), users);

            var response = await controller.OrderCancellation(new OrderCancellationRequestDto { EntitlementId = Guid.Empty });

            Assert.Equal("no_pending_order", Unwrap(response).Body.Code);
        }

        // ---------- fakes ----------

        private static (int Status, OrderCancellationResponseDto Body) Unwrap(IActionResult result)
        {
            var obj = Assert.IsAssignableFrom<ObjectResult>(result);
            return (obj.StatusCode ?? 0, Assert.IsType<OrderCancellationResponseDto>(obj.Value));
        }

        private static MyHubUserDto NewUser(string? hangfireJobId) =>
            new(Guid.NewGuid(), "buyer@test.local", "subscriber", true, "cus_1",
                DateTime.UtcNow, DateTime.UtcNow.AddDays(30), hangfireJobId);

        private static UsersController NewController(IWithdrawalService withdrawal,
            ThrowingUsersService? users = null, FakeCheckout? checkout = null, string? userId = UserId)
        {
            var controller = new UsersController(users ?? new ThrowingUsersService(),
                checkout ?? new FakeCheckout(refundSucceeds: true), withdrawal,
                new StubSettings(CoolingOffMode.DelayedAccess), NullLogger<UsersController>.Instance);

            var identity = userId == null
                ? new ClaimsIdentity()
                : new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "test");
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            };
            return controller;
        }

        private sealed class StubSettings : ISettingsService
        {
            private readonly MyHubSettingsModel _model;
            public StubSettings(CoolingOffMode mode) =>
                _model = new MyHubSettingsModel { CoolingOffMode = mode, CoolingOffDays = 14 };
            public MyHubSettingsModel Get() => _model;
            public Task Update(MyHubSettingsModel model) => throw new NotImplementedException();
        }

        private sealed class StubWithdrawal : IWithdrawalService
        {
            private readonly WithdrawalOutcome _outcome;
            private readonly Guid _entitlementId;
            public StubWithdrawal(WithdrawalOutcome outcome, Guid entitlementId)
            { _outcome = outcome; _entitlementId = entitlementId; }

            public Task<WithdrawalResult> WithdrawFromPurchase(string userId, Guid entitlementId) =>
                Task.FromResult(_outcome == WithdrawalOutcome.Withdrawn
                    ? WithdrawalResult.Ok(_entitlementId, DateTime.UtcNow)
                    : WithdrawalResult.Refused(_outcome, _entitlementId, "refused"));
        }

        /// <summary>Records which refund primitive was used — the whole point of the rebuild is that the
        /// one-time path refunds BY REFERENCE and never by "the customer's latest payment".</summary>
        private sealed class FakeCheckout : ICheckoutService
        {
            private readonly bool _refundSucceeds;
            private readonly Func<Task>? _onRefund;
            public FakeCheckout(bool refundSucceeds, Func<Task>? onRefund = null)
            { _refundSucceeds = refundSucceeds; _onRefund = onRefund; }

            public string? LastRefundedReference { get; private set; }
            public string? LastRefundedUserId { get; private set; }

            // onRefund stands in for what happens at the provider while the refund call is in flight,
            // e.g. the refund's own charge.refunded webhook being processed first.
            public async Task<bool> RefundPayment(string paymentReference)
            {
                LastRefundedReference = paymentReference;
                if (_onRefund != null) await _onRefund();
                return _refundSucceeds;
            }

            public Task<bool> RefundCanceledOrder(string userId)
            { LastRefundedUserId = userId; return Task.FromResult(_refundSucceeds); }

            public bool PaymentsEnabled => true;
            public Task<bool> HasUserActiveSubscription(string customerId) => throw new NotImplementedException();
            public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => throw new NotImplementedException();
            public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> IsSessionPaymentPaid(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotImplementedException();
            public Task<bool> CancelSubscription(string userId) => throw new NotImplementedException();
        }

        /// <summary>
        /// Reproduces the shape of the bug: DeleteBackgroundJobForUser THROWS unless a test opts in,
        /// standing in for Hangfire's Delete(null HangfireJobId). A test that reaches it without a
        /// pending job fails the way production did.
        /// </summary>
        private sealed class ThrowingUsersService : IUsersService
        {
            public MyHubUserDto? User { get; set; }
            public bool AllowJobDelete { get; set; }
            public bool Touched { get; private set; }
            public bool JobDeleted { get; private set; }
            public bool DatesReset { get; private set; }

            public Task<MyHubUserDto> GetUserById(string userId) => Task.FromResult(User!);

            public Task<bool> DeleteBackgroundJobForUser(string userId)
            {
                Touched = true;
                if (!AllowJobDelete) throw new ArgumentNullException(nameof(userId), "Hangfire Delete(null jobId) — the 500 this ticket removes.");
                JobDeleted = true;
                return Task.FromResult(true);
            }

            public Task<bool> ResetSubscriptionDates(string customerId) { DatesReset = true; return Task.FromResult(true); }

            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public bool HasUserAScheduledSubscription(string hangfireJobId) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<MemoryStream> GenerateExcelFile(IEnumerable<MyHubUserDto> users) => throw new NotImplementedException();
        }
    }
}
