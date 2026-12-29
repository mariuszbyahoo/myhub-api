using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The save rules of every section type, driven by the contract fixtures (DTOs/Contract): each fixture is a valid
    // document, each case below breaks or stretches one field of it.
    public class SectionRulesTests
    {
        private static readonly string Contract = Path.Combine(FindRoot(), "MyHub.VideoHosting.DTOs", "Contract");

        private static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MyHub.VideoHosting.sln"))) dir = dir.Parent;
            return dir!.FullName;
        }

        private static JsonObject Fixture(string name) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Contract, "fixtures", name + ".json")))!["section"]!.AsObject();

        private static string? Validate(params JsonObject[] sections) => SectionRules.Validate(
            JsonSerializer.Deserialize<List<Section>>("[" + string.Join(",", sections.Select(s => s.ToJsonString())) + "]", SectionJson.Options)!);

        private static string X(int n) => new('x', n);

        // Sets "parts.0.title" style paths; "null" removes the value.
        private static JsonObject With(JsonObject root, string path, string json)
        {
            var keys = path.Split('.');
            JsonNode node = root;
            foreach (var key in keys[..^1]) node = int.TryParse(key, out var i) ? node[i]! : node[key]!;
            var value = JsonNode.Parse(json);
            if (int.TryParse(keys[^1], out var last)) node[last] = value; else node[keys[^1]] = value;
            return root;
        }

        private static string Texts(int count, int length = 3) => JsonSerializer.Serialize(Enumerable.Repeat(X(length), count));
        private static string Text(int length) => JsonSerializer.Serialize(X(length));

        [Fact]
        public void The_contract_lists_exactly_the_types_of_the_model()
        {
            var listed = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(Contract, "section-types.json")));
            Assert.Equal(SectionRules.AllTypes, listed);
        }

        [Fact]
        public void Every_fixture_saves_and_round_trips_with_reordered_keys()
        {
            foreach (var file in Directory.GetFiles(Path.Combine(Contract, "fixtures"), "*.json"))
            {
                var section = Fixture(Path.GetFileNameWithoutExtension(file));
                Assert.Null(Validate(Fixture(Path.GetFileNameWithoutExtension(file))));
                var reordered = "{" + string.Join(",", section.Reverse().Select(p => $"{JsonSerializer.Serialize(p.Key)}:{p.Value?.ToJsonString() ?? "null"}")) + "}";
                var a = JsonSerializer.Deserialize<Section>(section.ToJsonString(), SectionJson.Options);
                var b = JsonSerializer.Deserialize<Section>(reordered, SectionJson.Options);
                Assert.Equal(JsonSerializer.Serialize(a, SectionJson.Options), JsonSerializer.Serialize(b, SectionJson.Options));
            }
        }

        public static IEnumerable<object[]> Limits() => new (string Fixture, string Path, string Ok, string Bad)[]
        {
            ("hero", "badge", Text(40), Text(41)),
            ("hero", "priceLabel", Text(60), Text(61)),
            ("hero", "titleSecondLine", Text(200), Text(201)),
            ("hero", "overlayStrength", "100", "101"),
            ("hero", "overlayStrength", "0", "-1"),
            ("testimonials", "items.0.meta", Text(120), Text(121)),
            ("callout", "icon", Text(8), Text(9)),
            ("callout", "heading", Text(200), Text(201)),
            ("callout", "heading", Text(1), "\" \""),
            ("callout", "body", Text(2000), Text(2001)),
            ("callout", "items", Texts(12, 200), Texts(13)),
            ("callout", "items", Texts(1, 200), Texts(1, 201)),
            ("courseOffer", "courseName", Text(150), Text(151)),
            ("courseOffer", "courseName", Text(1), "\"\""),
            ("courseOffer", "courseDescription", Text(500), Text(501)),
            ("courseOffer", "price", "0", "-0.01"),
            ("courseOffer", "price", "10.99", "10.999"),
            ("courseOffer", "price", "1", "null"),
            ("courseOffer", "currency", "\"EUR\"", "\"pln\""),
            ("courseOffer", "currency", "\"PLN\"", "\"PLN\\n\""),
            ("courseOffer", "regularPrice", "12997.01", "12997"),
            ("courseOffer", "lowestPrice30Days", "1", "null"),
            ("courseOffer", "features", Texts(20, 200), Texts(21)),
            ("courseOffer", "note", Text(300), Text(301)),
            ("courseOffer", "cta.label", Text(80), "\"\""),
            ("courseOffer", "cta.target", "\"http://example.com/\"", "\"/on-this-site\""),
            ("instructor", "name", Text(120), Text(121)),
            ("instructor", "role", Text(120), Text(121)),
            ("instructor", "bio", Text(3000), Text(3001)),
            ("instructor", "bio", Text(1), "null"),
            ("instructor", "imageUrl", "\"/brand/x.jpg\"", "\"http://example.com/x.jpg\""),
            ("instructor", "imageUrl", "\"\"", "\"data:image/png;base64,AA\""),
            ("instructor", "highlights", Texts(8), Texts(9)),
            ("instructor", "links.0.label", Text(60), Text(61)),
            ("curriculum", "summary", Text(500), Text(501)),
            ("curriculum", "parts.0.title", Text(200), "\"\""),
            ("curriculum", "parts.0.description", Text(500), Text(501)),
            ("curriculum", "parts.0.lessons.0.durationMinutes", "1440", "1441"),
            ("curriculum", "parts.0.lessons.0.durationMinutes", "null", "0"),
            ("curriculum", "parts.0.lessons.0.title", Text(200), Text(201)),
            ("curriculum", "parts", """[{"title":"x"}]""", "[]"),
            ("factsRow", "items", """[{"text":"x"}]""", "[]"),
            ("factsRow", "items.0.text", Text(120), Text(121)),
            ("factsRow", "items.0.label", Text(60), Text(61)),
            ("cardGrid", "columns", "3", "4"),
            ("cardGrid", "columns", "1", "0"),
            ("cardGrid", "cards.0.heading", Text(200), "null"),
            ("cardGrid", "cards.0.items", Texts(20, 300), Texts(21)),
            ("priceTiers", "tiers.0.minPeople", "1000", "0"),
            ("priceTiers", "tiers.0.price", "0", "null"),
            ("priceTiers", "tiers.0.suffix", Text(60), Text(61)),
            ("priceTiers", "tiers", """[{"label":"x","price":1}]""", "[]"),
            ("sectionBand", "title", Text(120), Text(121)),
            ("inquiryForm", "fields.email.enabled", "true", "false"),
            ("inquiryForm", "consentText", Text(1000), "\"\""),
            ("inquiryForm", "submitLabel", Text(60), "null"),
            ("inquiryForm", "anchorId", "\"zapis\"", "null"),
            ("inquiryForm", "fields.fullName.label", Text(200), "\"\""),
            ("inquiryForm", "fields.audience.options", Texts(20, 100), "[]"),
            ("inquiryFormExternal", "externalUrl", "\"https://example.com/\"", "\"/form\""),
            ("inquiryFormExternal", "buttonLabel", Text(80), "\"\""),
        }.Select(c => new object[] { c.Fixture, c.Path, c.Ok, c.Bad });

        [Theory]
        [MemberData(nameof(Limits))]
        public void Values_at_the_limit_save_and_one_past_it_does_not(string fixture, string path, string ok, string bad)
        {
            Assert.Null(Validate(With(Fixture(fixture), path, ok)));
            var error = Validate(With(Fixture(fixture), path, bad));
            Assert.NotNull(error);
            Assert.StartsWith($"Section 0 ({Fixture(fixture)["type"]}): ", error);
        }

        private static readonly string[] Unsafe =
        {
            "javascript:alert(1)", "JaVaScRiPt:alert(1)", " javascript:alert(1)", "java\nscript:alert(1)", "data:text/html,x", "vbscript:x",
        };
        public static IEnumerable<object[]> UnsafeUrls() => Unsafe.Select(u => new object[] { u });

        [Theory]
        [MemberData(nameof(UnsafeUrls))]
        [InlineData("//example.com/a")]
        [InlineData("/\\example.com")]
        [InlineData("https://user:pass@example.com/")]
        [InlineData("ftp://example.com/")]
        [InlineData("")]
        public void New_types_accept_only_real_links(string url)
        {
            var json = JsonSerializer.Serialize(url);
            Assert.NotNull(Validate(With(Fixture("courseOffer"), "cta.target", json)));
            Assert.NotNull(Validate(With(Fixture("instructor"), "links.0.url", json)));
            Assert.NotNull(Validate(With(Fixture("inquiryFormExternal"), "externalUrl", json)));
            if (url != "") Assert.NotNull(Validate(With(Fixture("instructor"), "imageUrl", json)));
        }

        // {0} is the URL.
        public static readonly string[] OldDocuments =
        {
            """{"type":"hero","heading":"","cta":{"label":"","mode":"BookCall","target":{0}}}""",
            """{"type":"hero","heading":"","backgroundImageKey":{0}}""",
            """{"type":"ctaBanner","cta":{"label":"","mode":"ExternalUrl","target":{0}}}""",
            """{"type":"pricing","tiers":[{"name":"","price":"","features":[],"cta":{"label":"","mode":"ExternalUrl","target":{0}}}]}""",
            """{"type":"footer","columns":[{"links":[{"label":"","url":{0}}]}]}""",
            """{"type":"logoStrip","logos":[{"imageUrl":"","url":{0}}]}""",
            """{"type":"logoStrip","logos":[{"imageUrl":{0}}]}""",
            """{"type":"gallery","images":[{"imageUrl":{0}}]}""",
        };

        [Fact]
        public void Old_types_refuse_unsafe_schemes_and_still_take_blanks_and_odd_values()
        {
            foreach (var template in OldDocuments)
            {
                foreach (var ok in new[] { "null", "\"\"", "\"example.com\"", "\"r2/key.jpg\"", "\"/library\"", "\"mailto:a@example.com\"", "\"#top\"" })
                    Assert.Null(Validate(JsonNode.Parse(template.Replace("{0}", ok))!.AsObject()));
                foreach (var bad in Unsafe)
                    Assert.Contains("unsafe", Validate(JsonNode.Parse(template.Replace("{0}", JsonSerializer.Serialize(bad)))!.AsObject()) ?? "");
            }
            foreach (var plain in new[] { "richText", "featureGrid", "testimonials", "faq", "videoShowcase", "hero", "pricing", "footer", "logoStrip", "gallery" })
                Assert.Null(Validate(new JsonObject { ["type"] = plain }));
        }

        [Theory]
        [InlineData("zapis")]
        [InlineData("a_b-9")]
        public void Anchors_are_accepted_on_any_type(string id) => Assert.Null(Validate(new JsonObject { ["type"] = "faq", ["anchorId"] = id }));

        [Theory]
        [InlineData("")]
        [InlineData("Zapis")]
        [InlineData("a b")]
        [InlineData("a\"b")]
        [InlineData("a\n")]
        [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        public void Other_anchors_are_refused(string id) => Assert.Contains("anchorId", Validate(new JsonObject { ["type"] = "faq", ["anchorId"] = id }));

        [Fact]
        public void Rules_across_sections()
        {
            JsonObject Anchored(string id) => new() { ["type"] = "faq", ["anchorId"] = id };
            Assert.Null(Validate(Anchored("a"), Anchored("b")));
            Assert.StartsWith("Section 1 (faq): anchorId \"a\"", Validate(Anchored("a"), Anchored("a")));
            Assert.StartsWith("Section 1 (courseOffer): a page can have only one", Validate(Fixture("courseOffer"), Fixture("courseOffer")));
            JsonObject Lessons(int n) => With(Fixture("curriculum"), "parts", $$"""[{"title":"a","lessons":[{{string.Join(",", Enumerable.Repeat("{\"title\":\"l\"}", n))}}]}]""");
            Assert.Null(Validate(Lessons(100), Lessons(100), Lessons(100)));
            Assert.Contains("300 lessons", Validate(Lessons(100), Lessons(100), Lessons(100), Lessons(1)));
            Assert.Contains("body or at least one item", Validate(With(With(Fixture("callout"), "body", "null"), "items", "[]")));
            Assert.Null(Validate(With(With(Fixture("courseOffer"), "regularPrice", "null"), "lowestPrice30Days", "null")));
        }

        [Fact]
        public void Null_lists_are_a_message_not_a_crash()
        {
            foreach (var (fixture, list) in new[] { ("callout", "items"), ("courseOffer", "features"), ("instructor", "links"), ("curriculum", "parts"), ("factsRow", "items"), ("cardGrid", "cards"), ("priceTiers", "tiers") })
            {
                Assert.NotNull(Validate(With(Fixture(fixture), list, "null")));
                Assert.NotNull(Validate(With(Fixture(fixture), list, "[null]")));
            }
        }
    }

    public class PageThemeTests
    {
        [Theory]
        [InlineData("--c-gold", "url(https://x.example/a)")]
        [InlineData("--c-gold", "URL(https://x.example/a)")]
        [InlineData("--c-gold", "uRl(x)")]
        [InlineData("--c-gold", "red; } body { color: red")]
        [InlineData("--font-body", "#ffffff")]
        [InlineData("--evil", "#ffffff")]
        public void Tokens_pass_the_branding_whitelist_or_the_theme_is_refused(string name, string value)
        {
            var theme = new PageTheme { Tokens = new() { [name] = value } };
            Assert.Contains(name, PageTheme.Validate(theme));
            Assert.Empty(PageTheme.Resolve(theme));
            Assert.Null(PageHtml.ThemeStyle(theme));
        }

        [Fact]
        public void Presets_are_the_known_ones()
        {
            Assert.Null(PageTheme.Validate(null));
            Assert.Null(PageTheme.Validate(new PageTheme { Preset = "Editorial", Tokens = new() { ["--c-gold"] = "#ff7a1f" } }));
            Assert.Contains("preset", PageTheme.Validate(new PageTheme { Preset = "Nope" }));
            foreach (var preset in PageTheme.Presets.Values)
                Assert.Equal(DTOs.Settings.BrandingPolicy.CanonicalTokens.Order(), preset.Keys.Order());
        }
    }

    public class PageTextsTests
    {
        [Theory]
        [InlineData(0, "PLN", "0 zł")]
        [InlineData(997, "PLN", "997 zł")]
        [InlineData(1440.5, "USD", "1440,50 USD")]
        [InlineData(12997, "EUR", "12 997 €")]
        [InlineData(1000000, "PLN", "1 000 000 zł")]
        [InlineData(0.05, "PLN", "0,05 zł")]
        // test backfill: four digits are not grouped, five are; a third decimal is cut, not rounded
        [InlineData(9999, "PLN", "9999 zł")]
        [InlineData(10000, "PLN", "10 000 zł")]
        [InlineData(9.999, "EUR", "9,99 €")]
        public void Prices(double value, string currency, string expected) =>
            Assert.Equal(expected, PriceFormat.Format((decimal)value, currency).Replace('\u00a0', ' '));

        [Theory]
        [InlineData("pln", "997 pln")]
        [InlineData("GBP", "997 GBP")]
        public void A_code_without_a_symbol_is_shown_as_given_never_as_another_currency(string currency, string expected)
            => Assert.Equal(expected, PriceFormat.Format(997, currency).Replace('\u00a0', ' '));

        [Theory]
        [InlineData(1, "1 lekcja")]
        [InlineData(3, "3 lekcje")]
        [InlineData(5, "5 lekcji")]
        [InlineData(12, "12 lekcji")]
        [InlineData(14, "14 lekcji")]
        [InlineData(22, "22 lekcje")]
        [InlineData(0, "0 lekcji")]
        public void Polish_counts(int n, string expected) => Assert.Equal(expected, PageTexts.For("pl").LessonCount(n));

        [Fact]
        public void English_is_the_fallback()
        {
            Assert.Equal("2 lessons", PageTexts.For(null).LessonCount(2));
            Assert.Equal("22 lessons", PageTexts.For("de").LessonCount(22));
            Assert.Equal("2 h", PageTexts.For("en").Duration(120));
            Assert.Equal("1 godz. 5 min", PageTexts.For("pl").Duration(65));
        }
    }

    public class InquiryRulesTests
    {
        private static InquiryFormSection Form() => new()
        {
            AnchorId = "zapis",
            Fields = new()
            {
                FullName = new() { Enabled = true, Label = "N" }, Email = new() { Enabled = true, Label = "E" },
                PeopleCount = new() { Enabled = true, Label = "P" }, Audience = new() { Enabled = true, Label = "A", Options = new() { "Grupa", "Firma" } },
                Message = new() { Enabled = true, Label = "M" },
            },
        };
        private static InquirySubmission Sent() => new() { FullName = " Jan ", Email = "jan@example.com", Consent = "true" };

        [Fact]
        public void Keeps_trimmed_enabled_filled_fields_only()
        {
            var sent = Sent();
            sent.Company = "switched off";
            sent.PeopleCount = "12";
            sent.Message = "  ";
            var (values, errors) = InquiryRules.Validate(Form(), sent);
            Assert.Empty(errors);
            Assert.Equal(new Dictionary<string, string> { ["fullName"] = "Jan", ["email"] = "jan@example.com", ["peopleCount"] = "12" }, values);
        }

        [Fact]
        public void Required_fields_and_consent()
        {
            var (_, errors) = InquiryRules.Validate(Form(), new InquirySubmission());
            Assert.Equal(new Dictionary<string, string> { ["fullName"] = "required", ["email"] = "required", ["consent"] = "consent" }, errors);
            var sent = Sent();
            sent.Consent = "false";
            Assert.Equal("consent", Assert.Single(InquiryRules.Validate(Form(), sent).Errors).Value);
        }

        [Theory]
        [InlineData("peopleCount", "0", "number")]
        [InlineData("peopleCount", "1001", "number")]
        [InlineData("peopleCount", "1.5", "number")]
        [InlineData("peopleCount", "1000", null)]
        [InlineData("peopleCount", "1", null)]
        [InlineData("audience", "Firma", null)]
        [InlineData("audience", "Inne", "option")]
        [InlineData("email", "jan", "email")]
        [InlineData("email", "jan@localhost", "email")]
        [InlineData("email", "Jan <jan@example.com>", "email")]
        [InlineData("email", "a@example.com,b@example.com", "email")]
        public void Values(string field, string value, string? error)
        {
            var sent = Sent();
            typeof(InquirySubmission).GetProperty(char.ToUpperInvariant(field[0]) + field[1..])!.SetValue(sent, value);
            var errors = InquiryRules.Validate(Form(), sent).Errors;
            if (error == null) Assert.Empty(errors); else Assert.Equal(error, errors[field]);
        }

        [Fact]
        public void Message_length()
        {
            var sent = Sent();
            sent.Message = new string('x', 3000);
            Assert.Empty(InquiryRules.Validate(Form(), sent).Errors);
            sent.Message += "x";
            Assert.Equal("tooLong", InquiryRules.Validate(Form(), sent).Errors["message"]);
        }

        [Fact]
        public void Csv_quotes_values_and_defuses_formulas()
        {
            var csv = System.Text.Encoding.UTF8.GetString(InquiryCsv.Write(new[] { new InquiryDto(Guid.Empty, "zapis", new DateTime(2026, 12, 19, 8, 5, 0, DateTimeKind.Utc),
                new Dictionary<string, string> { ["fullName"] = "=HYPERLINK(1)", ["message"] = "a \"b\", c\nd" }) }));
            Assert.StartsWith("\uFEFF\"createdUtc\",\"form\",\"fullName\"", csv);
            Assert.Contains("\"2026-12-19 08:05:00\",\"zapis\",\"'=HYPERLINK(1)\"", csv);
            Assert.Contains("\"a \"\"b\"\", c\nd\"", csv);
        }
    }
}
