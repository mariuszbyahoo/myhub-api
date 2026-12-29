using System.Collections.Generic;
using System.Text.Json;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // L4: the SEO head builder — canonical/og:url use the CLEAN client host, og:image only when it's a
    // real URL (no broken tag), and the JSON-LD is valid + script-embed-safe.
    public class MarketingSeoBuilderTests
    {
        private static PublishedPage Page(string? ogKey = null, string title = "MyHub — sell your videos", string? desc = "Host and sell.") =>
            new PublishedPage { Slug = "showcase", Title = title, MetaDescription = desc, OgImageKey = ogKey, Sections = new List<Section>() };

        [Fact]
        public void Canonical_uses_the_clean_client_host_not_the_api_host()
        {
            var seo = MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl", "MyHub");
            Assert.Equal("https://myhub.com.pl/showcase", seo.CanonicalUrl);
        }

        [Fact]
        public void Trailing_slash_in_client_base_does_not_double_up()
        {
            var seo = MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl/", "MyHub");
            Assert.Equal("https://myhub.com.pl/showcase", seo.CanonicalUrl);
        }

        [Fact]
        public void Once_showcase_redirects_its_urls_point_at_the_target_and_other_pages_do_not()
        {
            const string target = "https://promo.myhub.com.pl";

            var showcase = MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl", "MyHub", target);
            Assert.Equal(target, showcase.CanonicalUrl);
            Assert.Contains($"\"url\":\"{target}\"", showcase.JsonLd);
            Assert.DoesNotContain("myhub.com.pl/showcase", showcase.JsonLd);

            var other = Page();
            other.Slug = "offer";
            Assert.Equal("https://myhub.com.pl/offer", MarketingSeoBuilder.Build(other, "https://myhub.com.pl", "MyHub", target).CanonicalUrl);
            // Compose passes an empty string while SHOWCASE_REDIRECT_URL is unset.
            Assert.Equal("https://myhub.com.pl/showcase", MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl", "MyHub", "").CanonicalUrl);
        }

        [Fact]
        public void OgImage_is_set_only_for_a_full_url()
        {
            Assert.Equal("https://cdn/x.jpg", MarketingSeoBuilder.Build(Page("https://cdn/x.jpg"), "https://myhub.com.pl", "MyHub").OgImage);
            Assert.Null(MarketingSeoBuilder.Build(Page(""), "https://myhub.com.pl", "MyHub").OgImage);       // empty -> no tag
            Assert.Null(MarketingSeoBuilder.Build(Page("thumb.jpg"), "https://myhub.com.pl", "MyHub").OgImage); // relative -> no tag
        }

        [Fact]
        public void JsonLd_is_valid_and_carries_the_expected_graph()
        {
            var seo = MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl", "MyHub");
            using var doc = JsonDocument.Parse(seo.JsonLd); // must be valid JSON
            var root = doc.RootElement;
            Assert.Equal("https://schema.org", root.GetProperty("@context").GetString());
            var graph = root.GetProperty("@graph");
            var types = new List<string>();
            foreach (var node in graph.EnumerateArray()) types.Add(node.GetProperty("@type").GetString()!);
            Assert.Contains("Organization", types);
            Assert.Contains("WebSite", types);
            Assert.Contains("WebPage", types);
        }

        [Fact]
        public void JsonLd_is_script_embed_safe()
        {
            // A title trying to break out of the <script> must be unicode-escaped, not left literal.
            var seo = MarketingSeoBuilder.Build(Page(title: "</script><b>x"), "https://myhub.com.pl", "MyHub");
            Assert.DoesNotContain("</script>", seo.JsonLd);
            Assert.Contains("\\u003C", seo.JsonLd); // '<' escaped
        }

        [Fact]
        public void Site_name_defaults_to_MyHub()
        {
            Assert.Equal("MyHub", MarketingSeoBuilder.Build(Page(), "https://myhub.com.pl", null).SiteName);
        }
    }
}
