using MyHub.VideoHosting.DTOs.Pages;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // URL-safety rules for the page slug + NavCategory (both become URL segments): a-z 0-9 - _ only.
    // Diacritic literals use \u escapes so the assertions don't depend on the source file's encoding.
    public class SlugRulesTests
    {
        [Theory]
        [InlineData("pricing", true)]
        [InlineData("my-page", true)]
        [InlineData("a_b-2", true)]
        [InlineData("abc123", true)]
        [InlineData("", false)]              // empty
        [InlineData("my page", false)]       // space
        [InlineData("a b", false)]           // space
        [InlineData("ĄĘ", false)]  // "ĄĘ" diacritics
        [InlineData("zażółć", false)] // "zażółć"
        [InlineData("Docs", false)]          // uppercase
        [InlineData("hi!", false)]           // punctuation
        [InlineData("a/b", false)]           // slash
        public void IsValidSlug_enforces_the_charset(string value, bool expected) =>
            Assert.Equal(expected, SlugRules.IsValidSlug(value));

        [Theory]
        [InlineData(null, true)]             // no category
        [InlineData("", true)]               // no category
        [InlineData("docs", true)]
        [InlineData("my docs", false)]       // space
        [InlineData("Ą", false)]        // "Ą" diacritic
        [InlineData("Docs", false)]          // uppercase
        public void IsValidCategoryOrEmpty_allows_null_or_a_valid_segment(string? value, bool expected) =>
            Assert.Equal(expected, SlugRules.IsValidCategoryOrEmpty(value));

        [Theory]
        [InlineData("My Page", "my-page")]
        [InlineData("  Hello   World  ", "hello-world")]
        // "Zażółć Gęślą" -> Polish diacritics folded (incl. ł -> l)
        [InlineData("Zażółć Gęślą", "zazolc-gesla")]
        [InlineData("a--b__c", "a-b__c")]    // collapse repeated hyphens; keep underscores
        [InlineData("!!!", "")]              // nothing survives
        [InlineData(" Pricing ", "pricing")]
        public void Slugify_produces_a_valid_slug(string input, string expected)
        {
            var result = SlugRules.Slugify(input);
            Assert.Equal(expected, result);
            if (result.Length > 0) Assert.True(SlugRules.IsValidSlug(result), $"slugify output '{result}' must itself be valid");
        }
    }
}
