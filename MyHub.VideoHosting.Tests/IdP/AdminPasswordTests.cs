using System;
using System.Collections.Generic;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-174: there is no default admin password. A missing ADMIN_PASSWORD reads as null in every
    // environment (AdminSeeder decides what that means); a configured value is validated in Production only.
    // These pin that split, plus the rule that the value never leaks into the exception message.
    public class AdminPasswordTests
    {
        private static IConfiguration Cfg(string? password) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AdminPassword.ConfigurationKey] = password }).Build();

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Missing_password_reads_as_null_in_every_environment(string? password)
        {
            Assert.Null(AdminPassword.Read(Cfg(password), isProduction: true));
            Assert.Null(AdminPassword.Read(Cfg(password), isProduction: false));
        }

        [Theory]
        // Values chosen so they are not substrings of the exception text itself — the no-leak assertion
        // below would otherwise trip on wording like "is too short".
        [InlineData("Sh0rt!")]          // 6 chars
        [InlineData("Elev3nChar!")]     // 11 chars — one under the bar
        public void Production_refuses_to_start_on_a_short_password(string password)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => AdminPassword.Read(Cfg(password), isProduction: true));

            Assert.Contains(AdminPassword.ConfigurationKey, ex.Message);
            // The password itself must never surface in the message that lands in the container logs.
            Assert.DoesNotContain(password, ex.Message);
        }

        [Fact]
        public void Production_accepts_a_per_instance_password_and_returns_it_verbatim()
        {
            const string configured = "a-per-instance-secret";

            Assert.Equal(configured, AdminPassword.Read(Cfg(configured), isProduction: true));
        }

        [Fact]
        public void Production_accepts_a_password_exactly_at_the_minimum_length()
        {
            var configured = new string('x', AdminPassword.MinimumLength);

            Assert.Equal(configured, AdminPassword.Read(Cfg(configured), isProduction: true));
        }

        [Fact]
        public void Non_production_never_validates()
        {
            Assert.Equal("Sh0rt!", AdminPassword.Read(Cfg("Sh0rt!"), isProduction: false));
        }

        [Fact]
        public void Null_configuration_is_rejected()
        {
            Assert.Throws<ArgumentNullException>(() => AdminPassword.Read(null!, isProduction: true));
        }
    }
}
