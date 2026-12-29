using System;
using System.Collections.Generic;
using MyHub.VideoHosting.Services.Views;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-159: viewer keys. The anonymous key is a salted hash whose salt is HMAC(secret, UTC date): stable across
    // instances/restarts within a day, different the next day, and never derivable without the secret.
    public class ViewerKeyDeriverTests
    {
        private const string Secret = "unit-test-view-salt-secret-0123456789abcdef";
        private static readonly DateTimeOffset Day1 = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

        private static IConfiguration Config(string? secret) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ViewerKeyDeriver.SecretConfigurationKey] = secret,
            }).Build();

        [Fact]
        public void Anonymous_key_is_stable_within_a_utc_day_and_across_instances()
        {
            var a = new ViewerKeyDeriver(Secret).ForAnonymous("198.51.100.1", "UA", Day1);
            var b = new ViewerKeyDeriver(Secret).ForAnonymous("198.51.100.1", "UA", Day1.AddHours(14).AddMinutes(59));

            Assert.Equal(a, b);
            Assert.Matches("^anon:[0-9a-f]{64}$", a);
        }

        [Fact]
        public void Anonymous_key_rotates_with_the_utc_date_and_depends_on_the_secret_ip_and_user_agent()
        {
            var keys = new ViewerKeyDeriver(Secret);
            var baseline = keys.ForAnonymous("198.51.100.1", "UA", Day1);

            Assert.NotEqual(baseline, keys.ForAnonymous("198.51.100.1", "UA", Day1.AddDays(1)));
            Assert.NotEqual(baseline, keys.ForAnonymous("198.51.100.2", "UA", Day1));
            Assert.NotEqual(baseline, keys.ForAnonymous("198.51.100.1", "UA2", Day1));
            Assert.NotEqual(baseline, new ViewerKeyDeriver(Secret + "x").ForAnonymous("198.51.100.1", "UA", Day1));
        }

        [Fact]
        public void User_key_is_the_lower_cased_user_id()
        {
            Assert.Equal("user:abc-def", ViewerKeyDeriver.ForUser(" ABC-DEF "));
        }

        [Fact]
        public void Production_without_the_secret_refuses_to_start_naming_the_key()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => ViewerKeyDeriver.FromConfiguration(Config(null), isProduction: true));
            Assert.Contains(ViewerKeyDeriver.SecretConfigurationKey, ex.Message);
        }

        [Fact]
        public void Production_with_a_short_secret_refuses_to_start_without_logging_the_value()
        {
            const string shortSecret = "too-short-secret";
            var ex = Assert.Throws<InvalidOperationException>(() => ViewerKeyDeriver.FromConfiguration(Config(shortSecret), isProduction: true));
            Assert.DoesNotContain(shortSecret, ex.Message);
        }

        [Fact]
        public void Outside_production_a_missing_secret_falls_back_to_an_ephemeral_one()
        {
            var keys = ViewerKeyDeriver.FromConfiguration(Config(null), isProduction: false);
            Assert.True(keys.IsEphemeral);
            Assert.False(ViewerKeyDeriver.FromConfiguration(Config(Secret), isProduction: true).IsEphemeral);
        }
    }
}
