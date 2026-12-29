using System;
using System.Collections.Generic;
using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.API.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // Both the API and the mailbox used to fall back to localhost/guest/guest on a null RabbitMQ value. The real
    // Production failure is an EMPTY value (compose turns an unset ${RABBITMQ_PASSWORD} into ""), which ?? let
    // through. Production now validates null-or-blank and throws naming the key; Development keeps the old
    // fallbacks; Testing never reads broker config at all. These pin all three, plus the no-leak rule.
    public class RabbitMqConnectionSettingsTests
    {
        private const string Host = "rabbitmq";
        private const string User = "myhub-user";
        private const string Pass = "per-instance-broker-secret";

        private static Func<string, string?> Cfg(string? host, string? username, string? password)
        {
            var values = new Dictionary<string, string?>
            {
                [RabbitMqConnectionSettings.HostKey] = host,
                [RabbitMqConnectionSettings.UsernameKey] = username,
                [RabbitMqConnectionSettings.PasswordKey] = password,
            };
            return key => values[key];
        }

        [Theory]
        [InlineData(null, RabbitMqConnectionSettings.HostKey)]
        [InlineData("", RabbitMqConnectionSettings.HostKey)]
        [InlineData("   ", RabbitMqConnectionSettings.HostKey)]
        public void Production_refuses_to_start_on_a_missing_or_blank_host(string? host, string key)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RabbitMqConnectionSettings.Read(Cfg(host, User, Pass), isProduction: true));

            Assert.Contains(key, ex.Message);
            Assert.DoesNotContain(RabbitMqConnectionSettings.UsernameKey, ex.Message);
            Assert.DoesNotContain(RabbitMqConnectionSettings.PasswordKey, ex.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Production_refuses_to_start_on_a_missing_or_empty_username(string? username)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RabbitMqConnectionSettings.Read(Cfg(Host, username, Pass), isProduction: true));

            Assert.Contains(RabbitMqConnectionSettings.UsernameKey, ex.Message);
            Assert.DoesNotContain(RabbitMqConnectionSettings.HostKey, ex.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]   // the actual compose failure mode: unset RABBITMQ_PASSWORD -> ""
        public void Production_refuses_to_start_on_a_missing_or_empty_password(string? password)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RabbitMqConnectionSettings.Read(Cfg(Host, User, password), isProduction: true));

            Assert.Contains(RabbitMqConnectionSettings.PasswordKey, ex.Message);
            // Configured values must never surface in the message that lands in the container logs.
            Assert.DoesNotContain(Host, ex.Message);
            Assert.DoesNotContain(User, ex.Message);
        }

        [Fact]
        public void Production_names_every_missing_key_at_once()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RabbitMqConnectionSettings.Read(Cfg(null, "", null), isProduction: true));

            Assert.Contains(RabbitMqConnectionSettings.HostKey, ex.Message);
            Assert.Contains(RabbitMqConnectionSettings.UsernameKey, ex.Message);
            Assert.Contains(RabbitMqConnectionSettings.PasswordKey, ex.Message);
        }

        [Fact]
        public void Production_accepts_configured_values_verbatim()
        {
            var settings = RabbitMqConnectionSettings.Read(Cfg(Host, User, Pass), isProduction: true);

            Assert.Equal(Host, settings.Host);
            Assert.Equal(User, settings.Username);
            Assert.Equal(Pass, settings.Password);
        }

        [Fact]
        public void Non_production_keeps_the_old_null_fallbacks()
        {
            var settings = RabbitMqConnectionSettings.Read(Cfg(null, null, null), isProduction: false);

            Assert.Equal("localhost", settings.Host);
            Assert.Equal("guest", settings.Username);
            Assert.Equal("guest", settings.Password);
        }

        [Fact]
        public void Non_production_passes_configured_values_through()
        {
            var settings = RabbitMqConnectionSettings.Read(Cfg(Host, User, Pass), isProduction: false);

            Assert.Equal(Host, settings.Host);
            Assert.Equal(User, settings.Username);
            Assert.Equal(Pass, settings.Password);
        }

        [Fact]
        public void Null_reader_is_rejected()
        {
            Assert.Throws<ArgumentNullException>(() => RabbitMqConnectionSettings.Read(null!, isProduction: true));
        }

        [Fact]
        public void Api_messaging_fails_at_composition_in_production_when_broker_config_is_missing()
        {
            var configuration = new ConfigurationBuilder().Build();

            var ex = Assert.Throws<InvalidOperationException>(() =>
                new ServiceCollection().AddMyHubMessaging(configuration, isTesting: false, isProduction: true));

            Assert.Contains(RabbitMqConnectionSettings.PasswordKey, ex.Message);
        }

        [Fact]
        public void Api_messaging_under_testing_reads_no_broker_config_even_in_production_mode()
        {
            // Testing uses the in-memory transport; an empty configuration must not trip the Production guard.
            var configuration = new ConfigurationBuilder().Build();

            new ServiceCollection().AddMyHubMessaging(configuration, isTesting: true, isProduction: true);
        }
    }
}
