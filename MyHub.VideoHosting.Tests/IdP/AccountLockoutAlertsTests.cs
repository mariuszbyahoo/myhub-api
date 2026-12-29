using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // Test backfill (batch 3): AccountLockoutAlerts.OnRejectedAttemptAsync and LockoutAlertLedger.TryClaim.
    public class AccountLockoutAlertsTests
    {
        private static IdentityServiceHarness Harness(string? adminEmail = "ops@example.com")
            => new(new Dictionary<string, string?>
            {
                [AccountLockoutAlerts.AdminEmailKey] = adminEmail,
                [AccountLockoutAlerts.WebsiteNameKey] = "Acme",
            });

        private static bool AdminEventLogged(IdentityServiceHarness h)
            => h.Logs.Entries.Any(e => e.EventId.Id == AccountLockoutAlerts.AdminAccountLockedOutEvent.Id && e.Level == LogLevel.Warning);

        // ---------------- OnRejectedAttemptAsync ----------------

        [Fact]
        public async Task A_viewer_entering_lockout_gets_one_notice_at_their_own_address()
        {
            using var h = Harness();
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, wasLockedOut: false, "203.0.113.7");

            var mail = Assert.Single(await h.WaitForMailsAsync(1));
            Assert.Equal("viewer@example.com", mail.To);
            Assert.Equal("Your Acme account was temporarily locked", mail.Subject);
            Assert.False(AdminEventLogged(h));
        }

        [Fact]
        public async Task An_admin_entering_lockout_logs_the_event_and_alerts_the_admin_address_and_the_account()
        {
            using var h = Harness();
            var user = await h.CreateUserAsync("boss@example.com", admin: true);
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, wasLockedOut: false, "203.0.113.7");

            var mails = await h.WaitForMailsAsync(2);
            Assert.Equal(new[] { "boss@example.com", "ops@example.com" }, mails.Select(m => m.To).OrderBy(t => t));
            var alert = mails.Single(m => m.To == "ops@example.com");
            Assert.Contains("203.0.113.7", alert.Message);
            Assert.DoesNotContain("boss@example.com", alert.Message);
            Assert.True(AdminEventLogged(h));
        }

        [Fact]
        public async Task A_rejection_while_already_locked_alerts_nobody()
        {
            using var h = Harness();
            var user = await h.CreateUserAsync(admin: true);
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, wasLockedOut: true, null);

            Assert.Empty(await h.WaitForMailsAsync(1, maxMs: 300));
            Assert.False(AdminEventLogged(h));
            Assert.True(h.Ledger.TryClaim(user.Id, DateTimeOffset.UtcNow.AddMinutes(5)));   // nothing was claimed
        }

        [Fact]
        public async Task A_rejection_that_does_not_lock_the_account_alerts_nobody()
        {
            using var h = Harness();
            var user = await h.CreateUserAsync();
            await h.Users.AccessFailedAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, wasLockedOut: false, null);

            Assert.Empty(await h.WaitForMailsAsync(1, maxMs: 300));
        }

        [Fact]
        public async Task A_second_transition_in_the_same_lockout_window_sends_nothing_more()
        {
            using var h = Harness();
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.LockOutAsync(user);
            var alerts = h.Alerts();

            await alerts.OnRejectedAttemptAsync(user, false, null);
            await h.WaitForMailsAsync(1);
            await alerts.OnRejectedAttemptAsync(user, false, null);

            Assert.Single(await h.WaitForMailsAsync(2, maxMs: 300));
        }

        [Fact]
        public async Task An_admin_whose_own_address_is_the_admin_address_gets_only_the_alert()
        {
            using var h = Harness(adminEmail: "OPS@example.com");
            var user = await h.CreateUserAsync("ops@example.com", admin: true);
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, false, null);

            await h.WaitForMailsAsync(1);
            var mail = Assert.Single(await h.WaitForMailsAsync(2, maxMs: 300));
            Assert.Equal("[Acme] Admin account locked out", mail.Subject);
        }

        [Fact]
        public async Task An_admin_lockout_without_an_admin_address_still_logs_and_notifies_the_account()
        {
            using var h = Harness(adminEmail: null);
            var user = await h.CreateUserAsync("boss@example.com", admin: true);
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, false, null);

            await h.WaitForMailsAsync(1);
            Assert.Equal("boss@example.com", Assert.Single(await h.WaitForMailsAsync(2, maxMs: 300)).To);
            Assert.True(AdminEventLogged(h));
        }

        [Fact]
        public async Task A_failed_send_is_logged_not_thrown()
        {
            using var h = Harness();
            h.Email.Result = false;
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.LockOutAsync(user);

            await h.Alerts().OnRejectedAttemptAsync(user, false, null);

            await h.WaitForMailsAsync(1);
            for (var i = 0; i < 100 && !h.Logs.Entries.Any(e => e.Level == LogLevel.Error); i++) await Task.Delay(20);
            Assert.Contains(h.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("could not be sent"));
        }

        // ---------------- LockoutAlertLedger.TryClaim ----------------

        [Fact]
        public void TryClaim_succeeds_for_a_first_lockout()
            => Assert.True(new LockoutAlertLedger(new ManualTime(DateTimeOffset.Parse("2026-12-23T10:00:00Z")))
                .TryClaim("u1", DateTimeOffset.Parse("2026-12-23T10:05:00Z")));

        [Fact]
        public void TryClaim_refuses_a_second_claim_while_the_window_runs_even_with_a_later_end()
        {
            var time = new ManualTime(DateTimeOffset.Parse("2026-12-23T10:00:00Z"));
            var ledger = new LockoutAlertLedger(time);
            ledger.TryClaim("u1", time.GetUtcNow().AddMinutes(5));

            Assert.False(ledger.TryClaim("u1", time.GetUtcNow().AddHours(1)));
        }

        [Fact]
        public void TryClaim_succeeds_again_at_the_exact_end_of_the_window()
        {
            var time = new ManualTime(DateTimeOffset.Parse("2026-12-23T10:00:00Z"));
            var ledger = new LockoutAlertLedger(time);
            ledger.TryClaim("u1", time.GetUtcNow().AddMinutes(5));

            time.Advance(TimeSpan.FromMinutes(5));

            Assert.True(ledger.TryClaim("u1", time.GetUtcNow().AddMinutes(5)));
        }

        [Fact]
        public void TryClaim_tells_user_ids_apart_by_case()
        {
            var time = new ManualTime(DateTimeOffset.Parse("2026-12-23T10:00:00Z"));
            var ledger = new LockoutAlertLedger(time);
            ledger.TryClaim("user-a", time.GetUtcNow().AddMinutes(5));

            Assert.True(ledger.TryClaim("USER-A", time.GetUtcNow().AddMinutes(5)));
        }

        [Fact]
        public void TryClaim_keeps_a_running_window_when_more_than_1024_users_were_alerted()
        {
            var time = new ManualTime(DateTimeOffset.Parse("2026-12-23T10:00:00Z"));
            var ledger = new LockoutAlertLedger(time);
            ledger.TryClaim("still-locked", time.GetUtcNow().AddHours(1));
            for (var i = 0; i < 1100; i++) ledger.TryClaim("old-" + i, time.GetUtcNow().AddMinutes(1));
            time.Advance(TimeSpan.FromMinutes(2));

            ledger.TryClaim("new", time.GetUtcNow().AddMinutes(5));   // prunes the expired entries

            Assert.False(ledger.TryClaim("still-locked", time.GetUtcNow().AddMinutes(5)));
            Assert.True(ledger.TryClaim("old-0", time.GetUtcNow().AddMinutes(5)));
        }

        [Fact]
        public void TryClaim_without_a_time_provider_uses_the_system_clock()
        {
            var ledger = new LockoutAlertLedger();
            ledger.TryClaim("u1", DateTimeOffset.UtcNow.AddSeconds(-1));   // a window already over

            Assert.True(ledger.TryClaim("u1", DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    
        private sealed class ManualTime : TimeProvider
        {
            private DateTimeOffset _now;
            public ManualTime(DateTimeOffset now) => _now = now;
            public override DateTimeOffset GetUtcNow() => _now;
            public void Advance(TimeSpan by) => _now += by;
        }
    }
}
