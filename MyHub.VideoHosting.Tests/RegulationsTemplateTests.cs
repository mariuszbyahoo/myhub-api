using System;
using System.Security.Cryptography;
using System.Text;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DAL.Config;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The terms of service a fresh instance is seeded with. Only a Connect deploy passes a commission to the platform.
    public class RegulationsTemplateTests
    {
        [Fact]
        public void Connect_terms_are_byte_for_byte_the_known_template()
        {
            var html = RegulationsTemplate.For(PaymentMode.Connect);

            Assert.Equal(29107, html.Length);
            Assert.Equal("c9f6de59ae84448b435cdde5ec9fbd7f5f371cff683dc57974be570e16e078e6",
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant());
        }

        [Theory]
        [InlineData(PaymentMode.Connect)]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.None)]
        public void The_platform_developer_is_named_and_the_operator_stays_blank(PaymentMode mode)
        {
            var html = RegulationsTemplate.For(mode);

            Assert.Contains("Wykonawca Serwisu </strong><span style=\"background-color: transparent;\">" +
                "– Mariusz Budzisz (https://linkedin.com/in/mbudzisz)</span></li>", html);
            foreach (var gone in new[] { "Creative Cookies", "Dunikowskiego", "Piasecz", "0000869693", "1231479701" })
                Assert.DoesNotContain(gone, html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Nazwa Serwisu]", html);
            Assert.Contains("[xxx] z siedzibą w [xxx] [kod pocztowy]", html);
        }

        [Theory]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.None)]
        public void Other_modes_lose_the_commission_item_and_nothing_else(PaymentMode mode)
        {
            var html = RegulationsTemplate.For(mode);

            Assert.DoesNotContain("Prowizj", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("4.5", html);   // the removed item held the only reference to clause 4.5
            Assert.Equal(html, RegulationsTemplate.For(PaymentMode.Connect)
                .Replace(RegulationsTemplate.CommissionItem, "", StringComparison.Ordinal));
            Assert.StartsWith("<li ", RegulationsTemplate.CommissionItem);
            Assert.EndsWith("</li>", RegulationsTemplate.CommissionItem);
        }

        [Theory]
        [InlineData("Connect", true)]
        [InlineData("connect", true)]
        [InlineData("Standalone", false)]
        [InlineData("None", false)]
        [InlineData(null, false)]
        [InlineData("nonsense", false)]
        public void The_mode_comes_from_the_same_setting_as_the_payment_provider(string? mode, bool hasCommission)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("PaymentMode", mode) }).Build();

            Assert.Equal(hasCommission, RegulationsTemplate.For(configuration).Contains("Prowizj"));
        }
    }
}
