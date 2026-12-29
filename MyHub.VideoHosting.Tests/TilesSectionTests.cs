using System.Collections.Generic;
using System.Text.Json;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // Tiles section: round-trip through the shared options + the link rules (http(s) or a path on this site). Pure, no HTTP.
    public class TilesSectionTests
    {
        private static TileItem Tile(string url = "https://example.com/course") =>
            new() { Title = "Course", CtaLabel = "See the course", Url = url };

        private static string? Validate(TileItem tile) =>
            TileRules.Validate(new List<Section> { new RichTextSection { Body = "x" }, new TilesSection { Items = { tile } } });

        [Fact]
        public void Round_trips_with_type_discriminator()
        {
            var s = new TilesSection
            {
                Heading = "Kursy",
                Items = { new TileItem { Title = "A", PriceLabel = "997 zł", CtaLabel = "Zobacz kurs", Url = "https://example.com/a", ImageUrl = "/brand/courses/a.jpg" } },
            };
            var json = JsonSerializer.Serialize<Section>(s, SectionJson.Options);
            Assert.Contains("\"type\":\"tiles\"", json);
            var back = Assert.IsType<TilesSection>(JsonSerializer.Deserialize<Section>(json, SectionJson.Options));
            Assert.Equal("Kursy", back.Heading);
            var item = Assert.Single(back.Items);
            Assert.Equal(("A", "997 zł", "Zobacz kurs", "https://example.com/a", "/brand/courses/a.jpg"),
                (item.Title, item.PriceLabel, item.CtaLabel, item.Url, item.ImageUrl));
        }

        [Theory]
        [InlineData("https://example.com/a?b=c#d")]
        [InlineData("http://example.com/")]
        [InlineData("/p/course")]
        public void Http_links_and_site_paths_are_accepted(string url) => Assert.Null(Validate(Tile(url)));

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("JaVaScRiPt:alert(1)")]
        [InlineData(" javascript:alert(1)")]
        [InlineData("java\nscript:alert(1)")]
        [InlineData("data:text/html,<script>alert(1)</script>")]
        [InlineData("DATA:text/html;base64,AAAA")]
        [InlineData("vbscript:x")]
        [InlineData("file:///etc/passwd")]
        [InlineData("ftp://example.com/")]
        [InlineData("//example.com/a")]
        [InlineData("https://user:pass@example.com/")]
        [InlineData("")]
        [InlineData(null)]
        public void Any_other_link_is_refused_and_the_message_names_the_section(string? url)
        {
            var error = Validate(Tile(url!));
            Assert.NotNull(error);
            Assert.StartsWith("Section 1 (tiles), tile 0:", error);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("https://example.com/a.jpg")]
        [InlineData("/brand/courses/a.jpg")]
        public void An_image_is_optional_https_or_a_rooted_path(string? image)
        {
            var tile = Tile();
            tile.ImageUrl = image;
            Assert.Null(Validate(tile));
        }

        [Theory]
        [InlineData("http://example.com/a.jpg")]
        [InlineData("//example.com/a.jpg")]
        [InlineData("/\\example.com/a.jpg")]
        [InlineData("data:image/svg+xml,<svg/>")]
        [InlineData("javascript:alert(1)")]
        public void Any_other_image_is_refused(string image)
        {
            var tile = Tile();
            tile.ImageUrl = image;
            Assert.NotNull(Validate(tile));
        }

        [Fact]
        public void Title_and_label_are_required_but_the_price_label_is_not()
        {
            var tile = Tile();
            tile.PriceLabel = "";
            Assert.Null(Validate(tile));
            tile.Title = " ";
            Assert.NotNull(Validate(tile));
            tile = Tile();
            tile.CtaLabel = "";
            Assert.NotNull(Validate(tile));
        }

        [Fact]
        public void Documents_without_tiles_pass() =>
            Assert.Null(TileRules.Validate(new List<Section> { new RichTextSection { Body = "x" } }));
    }
}
