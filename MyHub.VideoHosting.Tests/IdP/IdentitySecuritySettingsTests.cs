using System;
using System.Collections.Generic;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-235 (RR-API-13): explicit, configurable lockout; Identity cookie attributes; one alert per lockout window.
    public class IdentitySecuritySettingsTests
    {
        private static IConfiguration Config(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        [Fact]
        public void Defaults_are_5_failures_for_5_minutes_and_lockout_on_for_new_users()
        {
            var settings = IdentitySecuritySettings.Read(Config(new()));
            var lockout = new LockoutOptions { AllowedForNewUsers = false };
            settings.ApplyLockout(lockout);

            Assert.True(lockout.AllowedForNewUsers);
            Assert.Equal(5, lockout.MaxFailedAccessAttempts);
            Assert.Equal(TimeSpan.FromMinutes(5), lockout.DefaultLockoutTimeSpan);
        }

        [Fact]
        public void Values_are_configurable()
        {
            var settings = IdentitySecuritySettings.Read(Config(new()
            {
                [IdentitySecuritySettings.MaxFailedAccessAttemptsKey] = "8",
                [IdentitySecuritySettings.LockoutMinutesKey] = "15",
            }));
            Assert.Equal(new IdentitySecuritySettings(8, 15), settings);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-1")]
        [InlineData("five")]
        public void Non_positive_or_non_numeric_values_stop_startup(string value)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => IdentitySecuritySettings.Read(Config(new()
            {
                [IdentitySecuritySettings.MaxFailedAccessAttemptsKey] = value,
            })));
            Assert.Contains(IdentitySecuritySettings.MaxFailedAccessAttemptsKey, ex.Message);
        }

        [Fact]
        public void Cookies_are_host_only_HttpOnly_Secure_Lax()
        {
            var options = new CookieAuthenticationOptions();
            options.Cookie.Domain = "example.com";
            options.Cookie.SameSite = SameSiteMode.None;
            IdentitySecuritySettings.ApplyCookie(options);

            Assert.Null(options.Cookie.Domain);
            Assert.Equal("/", options.Cookie.Path);
            Assert.True(options.Cookie.HttpOnly);
            Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
            Assert.Equal(SameSiteMode.Lax, options.Cookie.SameSite);
        }

        [Fact]
        public void Ledger_allows_one_alert_per_lockout_window()
        {
            var time = new ManualTime(DateTimeOffset.Parse("2026-12-07T10:00:00Z"));
            var ledger = new LockoutAlertLedger(time);
            var end = time.GetUtcNow().AddMinutes(5);

            Assert.True(ledger.TryClaim("u1", end));
            Assert.False(ledger.TryClaim("u1", end));        // same window
            Assert.True(ledger.TryClaim("u2", end));         // other account

            time.Advance(TimeSpan.FromMinutes(6));           // window over -> a new lockout alerts again
            Assert.True(ledger.TryClaim("u1", time.GetUtcNow().AddMinutes(5)));
        }

        // ---------------- direct tests (test backfill) ----------------

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void Read_treats_a_blank_value_as_unset(string blank)
        {
            var settings = IdentitySecuritySettings.Read(Config(new()
            {
                [IdentitySecuritySettings.MaxFailedAccessAttemptsKey] = blank,
                [IdentitySecuritySettings.LockoutMinutesKey] = blank,
            }));
            Assert.Equal(new IdentitySecuritySettings(5, 5), settings);
        }

        [Fact]
        public void Read_accepts_1_the_smallest_positive_value()
        {
            var settings = IdentitySecuritySettings.Read(Config(new()
            {
                [IdentitySecuritySettings.MaxFailedAccessAttemptsKey] = "1",
                [IdentitySecuritySettings.LockoutMinutesKey] = "1",
            }));
            Assert.Equal(new IdentitySecuritySettings(1, 1), settings);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("2147483648")]
        public void Read_names_the_lockout_minutes_key_when_it_is_invalid(string value)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => IdentitySecuritySettings.Read(Config(new()
            {
                [IdentitySecuritySettings.LockoutMinutesKey] = value,
            })));
            Assert.Contains(IdentitySecuritySettings.LockoutMinutesKey, ex.Message);
        }

        [Fact]
        public void ApplyLockout_replaces_framework_values_instead_of_keeping_them()
        {
            var lockout = new LockoutOptions { MaxFailedAccessAttempts = 99, DefaultLockoutTimeSpan = TimeSpan.FromDays(1) };

            new IdentitySecuritySettings(3, 7).ApplyLockout(lockout);

            Assert.Equal(3, lockout.MaxFailedAccessAttempts);
            Assert.Equal(TimeSpan.FromMinutes(7), lockout.DefaultLockoutTimeSpan);
        }

        [Fact]
        public void ApplyLockout_with_one_attempt_and_one_minute_locks_after_the_first_failure_for_a_minute()
        {
            var lockout = new LockoutOptions();

            new IdentitySecuritySettings(1, 1).ApplyLockout(lockout);

            Assert.Equal(1, lockout.MaxFailedAccessAttempts);
            Assert.Equal(TimeSpan.FromMinutes(1), lockout.DefaultLockoutTimeSpan);
            Assert.True(lockout.AllowedForNewUsers);
        }

        [Fact]
        public void ApplyLockout_converts_a_long_lockout_to_whole_minutes()
        {
            var lockout = new LockoutOptions();

            new IdentitySecuritySettings(5, 60 * 24 * 30).ApplyLockout(lockout);

            Assert.Equal(TimeSpan.FromDays(30), lockout.DefaultLockoutTimeSpan);
        }

        [Fact]
        public void ApplyCookie_never_leaves_a_request_dependent_secure_policy()
        {
            var options = new CookieAuthenticationOptions();
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.HttpOnly = false;

            IdentitySecuritySettings.ApplyCookie(options);

            Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
            Assert.True(options.Cookie.HttpOnly);
        }

        [Fact]
        public void ApplyCookie_resets_a_narrower_path_to_the_root()
        {
            var options = new CookieAuthenticationOptions();
            options.Cookie.Path = "/account";

            IdentitySecuritySettings.ApplyCookie(options);

            Assert.Equal("/", options.Cookie.Path);
        }

        [Fact]
        public void ApplyCookie_keeps_the_cookie_name_and_clears_a_domain_set_between_two_calls()
        {
            var options = new CookieAuthenticationOptions();
            options.Cookie.Name = "Identity.TwoFactorUserId";

            IdentitySecuritySettings.ApplyCookie(options);
            options.Cookie.Domain = ".acme.example.com";
            IdentitySecuritySettings.ApplyCookie(options);

            Assert.Equal("Identity.TwoFactorUserId", options.Cookie.Name);
            Assert.Equal(SameSiteMode.Lax, options.Cookie.SameSite);
            Assert.Null(options.Cookie.Domain);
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
