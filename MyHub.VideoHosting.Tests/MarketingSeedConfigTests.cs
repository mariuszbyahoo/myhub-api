using System.Collections.Generic;
using MyHub.VideoHosting.DAL.Config;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The marketing-page seed switch (Seed:MarketingPages). It must default to ON so an instance that does
    /// not set it (MyHub dev/prod) keeps seeding exactly as before; only an explicit "false" turns it off.
    /// </summary>
    public class MarketingSeedConfigTests
    {
        private static IConfiguration Config(string? value)
        {
            var data = new Dictionary<string, string?>();
            if (value != null) data[DALExtensions.MarketingSeedConfigKey] = value;
            return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
        }

        [Fact]
        public void Absent_key_keeps_seeding_on()
            => Assert.True(DALExtensions.IsMarketingSeedEnabled(Config(null)));

        [Theory]
        [InlineData("true")]
        [InlineData("True")]
        [InlineData("")]
        [InlineData("not-a-bool")]
        public void Anything_but_an_explicit_false_keeps_seeding_on(string value)
            => Assert.True(DALExtensions.IsMarketingSeedEnabled(Config(value)));

        [Theory]
        [InlineData("false")]
        [InlineData("False")]
        [InlineData("FALSE")]
        public void Explicit_false_turns_seeding_off(string value)
            => Assert.False(DALExtensions.IsMarketingSeedEnabled(Config(value)));

        [Fact]
        public void Env_var_form_maps_to_the_key()
        {
            // docker compose sets Seed__MarketingPages; the env provider maps "__" to ":".
            System.Environment.SetEnvironmentVariable("LWTEST_Seed__MarketingPages", "false");
            try
            {
                var cfg = new ConfigurationBuilder().AddEnvironmentVariables("LWTEST_").Build();
                Assert.False(DALExtensions.IsMarketingSeedEnabled(cfg));
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("LWTEST_Seed__MarketingPages", null);
            }
        }
    }
}
