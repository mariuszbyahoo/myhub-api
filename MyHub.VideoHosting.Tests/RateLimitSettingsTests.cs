using System;
using System.Collections.Generic;
using System.Net;
using MyHub.VideoHosting.API.Composition;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-182: rate-limit config is read once at startup (RateLimiting:<Policy>:{PermitLimit,WindowSeconds}),
    // falls back to the code defaults, and refuses to start on a non-positive value.
    public class RateLimitSettingsTests
    {
        private static IConfiguration Config(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        [Fact]
        public void Unset_keys_fall_back_to_the_defaults()
        {
            var settings = RateLimitingExtensions.ReadSettings(Config(new()));

            foreach (var (policy, expected) in RateLimitingExtensions.Defaults)
                Assert.Equal(expected, settings[policy]);
        }

        [Theory]
        // KAN-233 (design razor-removal §2.2): the /account defaults.
        [InlineData(RateLimitingExtensions.AccountLogin, 10, 60)]
        [InlineData(RateLimitingExtensions.Account2fa, 10, 60)]
        [InlineData(RateLimitingExtensions.AccountRegister, 5, 600)]
        [InlineData(RateLimitingExtensions.AccountEmail, 5, 600)]
        [InlineData(RateLimitingExtensions.AccountReset, 10, 600)]
        [InlineData(RateLimitingExtensions.AccountConfirm, 20, 600)]
        [InlineData(RateLimitingExtensions.AccountSession, 60, 60)]
        [InlineData(RateLimitingExtensions.AccountLogout, 30, 60)]
        [InlineData(RateLimitingExtensions.AccountManage, 10, 600)]
        [InlineData(RateLimitingExtensions.AccountLoginPerEmail, 10, 900)]
        [InlineData(RateLimitingExtensions.AccountRegisterPerEmail, 3, 3600)]
        [InlineData(RateLimitingExtensions.AccountEmailPerEmail, 3, 3600)]
        [InlineData(RateLimitingExtensions.Account2faPerUser, 5, 300)]
        public void Account_policy_defaults_match_the_design(string policy, int permitLimit, int windowSeconds)
        {
            var settings = RateLimitingExtensions.ReadSettings(Config(new()));
            Assert.Equal(new RateLimitPolicySettings(permitLimit, windowSeconds), settings[policy]);
        }

        [Fact]
        public void Account_policies_are_configurable_like_the_others()
        {
            var settings = RateLimitingExtensions.ReadSettings(Config(new()
            {
                ["RateLimiting:AccountRegister:PermitLimit"] = "2",
                ["RateLimiting:AccountRegister:WindowSeconds"] = "30",
            }));
            Assert.Equal(new RateLimitPolicySettings(2, 30), settings[RateLimitingExtensions.AccountRegister]);
        }

        [Fact]
        public void Configured_values_override_the_defaults_per_policy()
        {
            var settings = RateLimitingExtensions.ReadSettings(Config(new()
            {
                ["RateLimiting:AuthToken:PermitLimit"] = "5",
                ["RateLimiting:AuthToken:WindowSeconds"] = "10",
            }));

            Assert.Equal(new RateLimitPolicySettings(5, 10), settings[RateLimitingExtensions.AuthToken]);
            Assert.Equal(RateLimitingExtensions.Defaults[RateLimitingExtensions.AccountLogin], settings[RateLimitingExtensions.AccountLogin]);
        }

        [Theory]
        [InlineData("RateLimiting:AccountLogin:PermitLimit", "0")]
        [InlineData("RateLimiting:ErrorLog:WindowSeconds", "-1")]
        public void Non_positive_values_fail_fast(string key, string value)
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                RateLimitingExtensions.ReadSettings(Config(new() { [key] = value })));
            Assert.Contains(key, ex.Message);
        }

        [Fact]
        public void Client_ip_unmaps_ipv4_mapped_ipv6()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9").MapToIPv6();

            Assert.Equal("203.0.113.9", RateLimitingExtensions.ClientIp(ctx));
        }

        [Fact]
        public void Token_partition_key_without_a_buffered_form_is_ip_only()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");

            Assert.Equal("203.0.113.9|", RateLimitingExtensions.TokenPartitionKey(ctx));
        }

        private static DefaultHttpContext TokenRequest(string? ip, string clientId)
        {
            var ctx = new DefaultHttpContext();
            if (ip != null) ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            ctx.Request.ContentType = "application/x-www-form-urlencoded";
            ctx.Features.Set<IFormFeature>(new FormFeature(new FormCollection(new Dictionary<string, StringValues>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = clientId,
            })));
            return ctx;
        }

        [Fact]
        public void Token_partition_key_combines_the_ip_with_the_trimmed_lower_cased_client_id()
            => Assert.Equal("203.0.113.9|6d3f8c62-abcd", RateLimitingExtensions.TokenPartitionKey(TokenRequest("203.0.113.9", "  6D3F8C62-ABCD ")));

        [Fact]
        public void Token_partition_key_caps_a_long_client_id_at_64_characters()
        {
            var key = RateLimitingExtensions.TokenPartitionKey(TokenRequest("203.0.113.9", new string('a', 65) + "tail"));

            Assert.Equal("203.0.113.9|" + new string('a', 64), key);
        }

        [Fact]
        public void Token_partition_key_keeps_a_client_id_of_exactly_64_characters()
        {
            var clientId = new string('b', 64);
            Assert.Equal("203.0.113.9|" + clientId, RateLimitingExtensions.TokenPartitionKey(TokenRequest("203.0.113.9", clientId)));
        }

        [Fact]
        public void Token_partition_key_without_a_remote_ip_uses_unknown()
            => Assert.Equal("unknown|client", RateLimitingExtensions.TokenPartitionKey(TokenRequest(null, "client")));
    }
}
