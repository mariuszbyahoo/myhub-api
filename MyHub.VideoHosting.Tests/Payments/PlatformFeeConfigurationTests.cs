using System.Collections.Generic;
using MyHub.VideoHosting.Infrastructure.ServiceCollectionExtension;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // The platform fee exists only where a platform does: on a Connect deploy. A leftover NettApplicationFee
    // in the env file of any other deploy must have no effect.
    public class PlatformFeeConfigurationTests
    {
        private static decimal Fee(string? mode, string? configured)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PaymentMode"] = mode,
                ["NettApplicationFee"] = configured,
                ["StripeTestAPIKey"] = "sk_test_x",
                ["StripeSecretAPIKey"] = "sk_test_x",
            }).Build();
            using var provider = new ServiceCollection().AddInfrastructureConfiguration(configuration).BuildServiceProvider();
            return provider.GetRequiredService<ApplicationFeeWrapper>().NettApplicationFee;
        }

        [Theory]
        [InlineData("Standalone", "0.1")]
        [InlineData("Standalone", null)]
        [InlineData("None", "0.1")]
        [InlineData("None", null)]
        [InlineData(null, "0.1")]   // no mode configured = None
        public void There_is_no_fee_outside_Connect(string? mode, string? configured)
            => Assert.Equal(0m, Fee(mode, configured));

        [Theory]
        [InlineData("0.1", 0.1)]
        [InlineData("0.05", 0.05)]
        [InlineData("", 0.1)]
        [InlineData(null, 0.1)]
        public void Connect_uses_the_configured_fee_or_the_default(string? configured, double expected)
            => Assert.Equal((decimal)expected, Fee("Connect", configured));
    }
}
