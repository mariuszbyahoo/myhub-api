using System.Collections.Generic;
using System.Text.Json;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // Embed section: storage round-trip + the URL allowlist that keeps arbitrary iframes out of documents.
    public class EmbedSectionTests
    {
        private static readonly string[] Allowed = { "https://mariuszbyahoo.github.io/orderbook-replay/" };

        [Fact]
        public void Embed_round_trips()
        {
            var s = new EmbedSection { Heading = "Demo", Url = "https://mariuszbyahoo.github.io/orderbook-replay/", Title = "Order Book Replay", Height = 1000, Caption = "Source" };
            var json = JsonSerializer.Serialize<Section>(s, SectionJson.Options);
            Assert.Contains("\"type\":\"embed\"", json);
            var back = Assert.IsType<EmbedSection>(JsonSerializer.Deserialize<Section>(json, SectionJson.Options));
            Assert.Equal("Demo", back.Heading);
            Assert.Equal(s.Url, back.Url);
            Assert.Equal("Order Book Replay", back.Title);
            Assert.Equal(1000, back.Height);
            Assert.Equal("Source", back.Caption);
        }

        [Theory]
        [InlineData("https://mariuszbyahoo.github.io/orderbook-replay/")]
        [InlineData("https://mariuszbyahoo.github.io/orderbook-replay")]
        [InlineData("https://mariuszbyahoo.github.io/orderbook-replay/index.html?bench=0")]
        [InlineData("https://MARIUSZBYAHOO.github.io/orderbook-replay/assets/x.js")]
        public void Allowed_urls(string url) => Assert.True(EmbedRules.IsAllowedUrl(url, Allowed));

        [Theory]
        [InlineData("http://mariuszbyahoo.github.io/orderbook-replay/")] // not https
        [InlineData("https://mariuszbyahoo.github.io/orderbook-replay-evil/")] // prefix must be segment-aligned
        [InlineData("https://mariuszbyahoo.github.io/other/")]
        [InlineData("https://evil.example/orderbook-replay/")]
        [InlineData("https://mariuszbyahoo.github.io.evil.example/orderbook-replay/")]
        [InlineData("https://user:pw@mariuszbyahoo.github.io/orderbook-replay/")] // userinfo
        [InlineData("https://mariuszbyahoo.github.io:8443/orderbook-replay/")] // port
        [InlineData("https://mariuszbyahoo.github.io/orderbook-replay/../other/")] // normalised -> /other/
        [InlineData("javascript:alert(1)")]
        [InlineData("/orderbook-replay/")]
        [InlineData("")]
        public void Rejected_urls(string url) => Assert.False(EmbedRules.IsAllowedUrl(url, Allowed));

        [Fact]
        public void Empty_allowlist_rejects_everything() =>
            Assert.False(EmbedRules.IsAllowedUrl("https://mariuszbyahoo.github.io/orderbook-replay/", new string[0]));

        [Fact]
        public void Validate_checks_title_height_and_reports_the_section_index()
        {
            var ok = new EmbedSection { Url = Allowed[0], Title = "T" };
            Assert.Null(EmbedRules.Validate(new List<Section> { new HeroSection(), ok }, Allowed));

            var noTitle = new EmbedSection { Url = Allowed[0], Title = " " };
            Assert.StartsWith("Section 1 (embed): title", EmbedRules.Validate(new List<Section> { new HeroSection(), noTitle }, Allowed));

            var tooTall = new EmbedSection { Url = Allowed[0], Title = "T", Height = EmbedRules.MaxHeight + 1 };
            Assert.Contains("height", EmbedRules.Validate(new List<Section> { tooTall }, Allowed));

            var badUrl = new EmbedSection { Url = "https://evil.example/", Title = "T" };
            Assert.Contains("url", EmbedRules.Validate(new List<Section> { badUrl }, Allowed));
        }
    }
}
