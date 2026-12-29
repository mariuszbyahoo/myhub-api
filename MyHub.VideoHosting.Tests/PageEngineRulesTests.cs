using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The page engine's layout and style options: columns (nesting, sizes), the common style, the new fields of hero,
    // featureGrid and ctaBanner, libraryPreview and image. And the promise that documents stored before them still load.
    public class PageEngineRulesTests
    {
        private static readonly string Root = FindRoot();

        private static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MyHub.VideoHosting.sln"))) dir = dir.Parent;
            return dir!.FullName;
        }

        private static JsonObject Fixture(string name) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "MyHub.VideoHosting.DTOs", "Contract", "fixtures", name + ".json")))!["section"]!.AsObject();

        private static List<Section> Parse(params JsonNode[] sections) =>
            JsonSerializer.Deserialize<List<Section>>("[" + string.Join(",", sections.Select(s => s.ToJsonString())) + "]", SectionJson.Options)!;

        private static string? Validate(params JsonNode[] sections) => SectionRules.Validate(Parse(sections));

        private static JsonObject Rich(string text = "x", string? anchor = null)
        {
            var o = new JsonObject { ["type"] = "richText", ["body"] = text };
            if (anchor != null) o["anchorId"] = anchor;
            return o;
        }

        private static JsonObject Columns(string ratio, params JsonNode[][] columns) => new()
        {
            ["type"] = "columns", ["ratio"] = ratio,
            ["columns"] = new JsonArray(columns.Select(blocks => (JsonNode)new JsonObject { ["blocks"] = new JsonArray(blocks.Select(b => b.DeepClone()).ToArray()) }).ToArray()),
        };

        // ── columns ─────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("1:1", 2)]
        [InlineData("3:2", 2)]
        [InlineData("2:3", 2)]
        [InlineData("1:1:1", 3)]
        public void Every_ratio_preset_takes_its_number_of_columns(string ratio, int count)
        {
            var columns = Enumerable.Range(0, count).Select(_ => new JsonNode[] { Rich() }).ToArray();
            Assert.Null(Validate(Columns(ratio, columns)));
            var wrong = Enumerable.Range(0, count == 2 ? 3 : 2).Select(_ => new JsonNode[] { Rich() }).ToArray();
            Assert.Contains("needs exactly", Validate(Columns(ratio, wrong)));
        }

        [Theory]
        [InlineData("1:2")]
        [InlineData("")]
        [InlineData("1:1:1:1")]
        [InlineData("2:1")]
        public void Another_ratio_is_refused(string ratio)
        {
            Assert.Contains("ratio must be one of", Validate(Columns(ratio, new JsonNode[] { Rich() }, new JsonNode[] { Rich() })));
        }

        [Fact]
        public void Columns_cannot_hold_columns()
        {
            var inner = Columns("1:1", new JsonNode[] { Rich() }, new JsonNode[] { Rich() });
            var error = Validate(Columns("1:1", new JsonNode[] { inner }, new JsonNode[] { Rich() }));
            Assert.Contains("columns cannot be nested inside columns", error);
            Assert.StartsWith("Section 0 (columns)", error);
        }

        [Fact]
        public void A_column_holds_at_most_twelve_blocks_and_the_section_twenty_four()
        {
            var twelve = Enumerable.Range(0, 12).Select(_ => (JsonNode)Rich()).ToArray();
            var thirteen = Enumerable.Range(0, 13).Select(_ => (JsonNode)Rich()).ToArray();
            Assert.Null(Validate(Columns("1:1", twelve, twelve)));
            Assert.Contains("at most 12 blocks", Validate(Columns("1:1", thirteen, new JsonNode[] { Rich() })));
            Assert.Contains("at most 24 blocks", Validate(Columns("1:1:1", twelve, twelve, new JsonNode[] { Rich() })));
        }

        [Fact]
        public void Every_non_container_type_may_sit_in_a_column()
        {
            foreach (var file in Directory.GetFiles(Path.Combine(Root, "MyHub.VideoHosting.DTOs", "Contract", "fixtures"), "*.json"))
            {
                var block = Fixture(Path.GetFileNameWithoutExtension(file));
                if ((string)block["type"]! == "columns") continue;
                block.Remove("anchorId"); // inquiryForm needs its own; nothing else does
                if ((string)block["type"]! == "inquiryForm") block["anchorId"] = "form";
                Assert.True(Validate(Columns("1:1", new[] { block }, new JsonNode[] { Rich() })) == null, Path.GetFileName(file));
            }
        }

        [Fact]
        public void A_block_in_a_column_is_checked_like_any_other_and_the_message_says_where()
        {
            var bad = new JsonObject { ["type"] = "image", ["imageUrl"] = "javascript:alert(1)", ["alt"] = "x" };
            var error = Validate(Columns("1:1", new JsonNode[] { Rich() }, new JsonNode[] { Rich(), bad }));
            Assert.Contains("columns[1].blocks[1] (image)", error);
        }

        [Fact]
        public void Anchors_are_unique_across_the_whole_page_blocks_included()
        {
            var inside = Columns("1:1", new JsonNode[] { Rich("a", "same") }, new JsonNode[] { Rich() });
            Assert.Contains("already used", Validate(inside, Rich("b", "same")));
            Assert.Null(Validate(inside, Rich("b", "other")));
        }

        [Fact]
        public void Only_one_course_offer_per_page_even_when_one_is_in_a_column()
        {
            var offer = JsonNode.Parse("""{"type":"courseOffer","courseName":"C","courseDescription":"D","price":10,"currency":"PLN","features":[],"cta":{"label":"Buy","mode":"ExternalUrl","target":"https://example.com/"}}""")!.AsObject();
            Assert.Null(Validate(Columns("1:1", new JsonNode[] { offer }, new JsonNode[] { Rich() })));
            Assert.Contains("only one course offer", Validate(offer.DeepClone(), Columns("1:1", new JsonNode[] { offer }, new JsonNode[] { Rich() })));
        }

        [Fact]
        public void Section_tree_flattens_depth_first()
        {
            var doc = Parse(Rich("one"), Columns("1:1", new JsonNode[] { Rich("two"), Rich("three") }, new JsonNode[] { Rich("four") }), Rich("five"));
            var bodies = SectionTree.Flatten(doc).OfType<RichTextSection>().Select(r => r.Body).ToArray();
            Assert.Equal(new[] { "one", "two", "three", "four", "five" }, bodies);
            Assert.Equal(6, SectionTree.Flatten(doc).Count());
        }

        [Fact]
        public void Columns_defaults_and_wire_names()
        {
            var s = Assert.IsType<ColumnsSection>(Parse(new JsonObject { ["type"] = "columns", ["columns"] = new JsonArray() })[0]);
            Assert.Equal((ColumnsGap.Normal, ColumnsVerticalAlign.Top, ColumnsMobile.Stack, "1:1"), (s.Gap, s.VerticalAlign, s.Mobile, s.Ratio));
            var json = JsonSerializer.Serialize(s, SectionJson.Options);
            Assert.Contains("\"gap\":\"normal\"", json);
            Assert.Contains("\"verticalAlign\":\"top\"", json);
            Assert.Contains("\"mobile\":\"stack\"", json);
            Assert.Throws<JsonException>(() => Parse(new JsonObject { ["type"] = "columns", ["gap"] = 2, ["columns"] = new JsonArray() }));
        }

        // ── common style ────────────────────────────────────────────────────────────────

        [Fact]
        public void Every_type_accepts_the_common_style_and_it_round_trips()
        {
            var style = JsonNode.Parse("""{"background":"accentCard","padding":"spacious","align":"center","width":"narrow"}""")!;
            foreach (var file in Directory.GetFiles(Path.Combine(Root, "MyHub.VideoHosting.DTOs", "Contract", "fixtures"), "*.json"))
            {
                var section = Fixture(Path.GetFileNameWithoutExtension(file));
                section["appearance"] = style.DeepClone();
                var parsed = Parse(section)[0];
                Assert.Equal(SectionBackground.AccentCard, parsed.Appearance!.Background);
                Assert.Equal(SectionPadding.Spacious, parsed.Appearance.Padding);
                Assert.Equal(SectionAlign.Center, parsed.Appearance.Align);
                Assert.Equal(SectionWidth.Narrow, parsed.Appearance.Width);
                var again = JsonNode.Parse(JsonSerializer.Serialize(parsed, SectionJson.Options))!["appearance"]!;
                Assert.Equal(style.ToJsonString(), again.ToJsonString());
            }
        }

        [Fact]
        public void Without_a_style_nothing_is_written_and_a_partial_style_writes_only_what_is_set()
        {
            Assert.DoesNotContain("appearance", JsonSerializer.Serialize(Parse(Rich())[0], SectionJson.Options));
            var partial = Parse(new JsonObject { ["type"] = "richText", ["body"] = "x", ["appearance"] = new JsonObject { ["align"] = "left" } })[0];
            Assert.Equal("{\"align\":\"left\"}", JsonNode.Parse(JsonSerializer.Serialize(partial, SectionJson.Options))!["appearance"]!.ToJsonString());
        }

        [Theory]
        [InlineData("background", "red")]
        [InlineData("padding", "huge")]
        [InlineData("align", "right")]
        [InlineData("width", "full")]
        [InlineData("background", "1")]
        public void An_unknown_style_value_is_refused_at_the_boundary(string key, string value)
        {
            Assert.Throws<JsonException>(() => Parse(new JsonObject { ["type"] = "richText", ["body"] = "x", ["appearance"] = new JsonObject { [key] = value } }));
        }

        // ── hero, featureGrid, ctaBanner ────────────────────────────────────────────────

        public static IEnumerable<object[]> Fields() => new (string Fixture, string Path, string Ok, string Bad)[]
        {
            ("heroRich", "eyebrow", "\"" + new string('x', 60) + "\"", "\"" + new string('x', 61) + "\""),
            ("heroRich", "titleStyle", "\"outline\"", "\"fancy\""),
            ("heroRich", "media.alt", "\"" + new string('x', 200) + "\"", "\"\""),
            ("heroRich", "media.imageUrl", "\"https://example.com/a.png\"", "\"http://example.com/a.png\""),
            ("heroRich", "secondaryCta.sectionAnchor", "\"tour\"", "\"Not valid!\""),
            ("heroRich", "secondaryCta.label", "\"ok\"", "\"\""),
            ("featureGridRich", "items.0.badge", "\"12345678\"", "\"123456789\""),
            ("featureGridRich", "items.0.note", "\"" + new string('x', 300) + "\"", "\"" + new string('x', 301) + "\""),
            ("featureGridRich", "items.0.link.url", "\"https://example.com/\"", "\"javascript:alert(1)\""),
            ("featureGridRich", "items.0.link.url", "\"/library\"", "\"//evil.example/\""),
            ("featureGridRich", "items.0.link.label", "\"ok\"", "\"\""),
            ("ctaBannerCard", "variant", "\"plain\"", "\"sparkly\""),
            ("ctaBannerCard", "layout", "\"stacked\"", "\"diagonal\""),
            ("ctaBannerCard", "secondaryCta.target", "\"https://example.com/\"", "\"data:text/html,x\""),
            ("image", "alt", "\"" + new string('x', 200) + "\"", "\"\""),
            ("image", "imageUrl", "\"/brand/a.png\"", "\"javascript:alert(1)\""),
            ("image", "caption", "\"" + new string('x', 300) + "\"", "\"" + new string('x', 301) + "\""),
        }.Select(c => new object[] { c.Fixture, c.Path, c.Ok, c.Bad });

        private static JsonObject With(JsonObject root, string path, string json)
        {
            var keys = path.Split('.');
            JsonNode node = root;
            foreach (var key in keys[..^1]) node = int.TryParse(key, out var i) ? node[i]! : node[key]!;
            var value = JsonNode.Parse(json);
            if (int.TryParse(keys[^1], out var last)) node[last] = value; else node[keys[^1]] = value;
            return root;
        }

        [Theory]
        [MemberData(nameof(Fields))]
        public void New_fields_have_limits(string fixture, string path, string ok, string bad)
        {
            Assert.Null(Validate(With(Fixture(fixture), path, ok)));
            // An unknown enum word fails when the body is read; anything else when the document is validated.
            var broken = With(Fixture(fixture), path, bad);
            try { Assert.NotNull(Validate(broken)); }
            catch (JsonException) { /* refused on read: the API answers 400 */ }
        }

        [Fact]
        public void The_old_title_rule_holds_until_a_title_style_is_chosen()
        {
            var legacy = Assert.IsType<HeroSection>(Parse(new JsonObject { ["type"] = "hero", ["heading"] = "A", ["titleSecondLine"] = "B" })[0]);
            Assert.Null(legacy.TitleStyle);
            Assert.DoesNotContain("titleStyle", JsonSerializer.Serialize(legacy, SectionJson.Options));
        }

        [Theory]
        [InlineData(3, true)]
        [InlineData(6, true)]
        [InlineData(9, true)]
        [InlineData(2, false)]
        [InlineData(10, false)]
        [InlineData(0, false)]
        [InlineData(-1, false)]
        public void The_library_preview_shows_three_to_nine_films(int count, bool ok)
        {
            var section = new JsonObject { ["type"] = "libraryPreview", ["count"] = count };
            Assert.Equal(ok, Validate(section) == null);
        }

        [Fact]
        public void The_library_preview_defaults_to_six_and_stores_no_film()
        {
            var s = Assert.IsType<LibraryPreviewSection>(Parse(new JsonObject { ["type"] = "libraryPreview" })[0]);
            Assert.Equal(6, s.Count);
            var json = JsonSerializer.Serialize(s, SectionJson.Options);
            Assert.DoesNotContain("film", json, StringComparison.OrdinalIgnoreCase);
        }

        // ── documents stored before all this ────────────────────────────────────────────

        public static IEnumerable<object[]> StoredDocuments()
        {
            foreach (var name in new[] { "about-v1", "showcase-v1" })
                yield return new object[] { name, File.ReadAllText(Path.Combine(Root, "MyHub.VideoHosting.Tests", "StoredPages", name + ".json")) };
            var kits = Path.Combine(Root, "deploy", "staging", "kits");
            foreach (var file in Directory.GetFiles(kits, "*.json").Order())
            {
                var kit = JsonNode.Parse(File.ReadAllText(file))!;
                var documents = kit["pages"]?["documents"]?.AsArray();
                if (documents == null) continue;
                foreach (var d in documents)
                    yield return new object[] { Path.GetFileNameWithoutExtension(file) + "/" + (string)d!["slug"]!, d["sections"]!.ToJsonString() };
            }
        }

        [Theory]
        [MemberData(nameof(StoredDocuments))]
        public void A_stored_document_loads_validates_and_is_written_back_unchanged(string name, string json)
        {
            var sections = JsonSerializer.Deserialize<List<Section>>(json, SectionJson.Options)!;
            Assert.NotEmpty(sections);
            Assert.True(sections.All(s => s.Appearance == null), name + ": no style appears from nowhere");
            // The documents of the first seeds hold blanks the strict rules refuse; the lenient ones for old types still pass.
            Assert.Null(SectionRules.Validate(sections));
            var written = JsonNode.Parse(JsonSerializer.Serialize(sections, SectionJson.Options))!.AsArray();
            var original = JsonNode.Parse(json)!.AsArray();
            Assert.Equal(original.Count, written.Count);
            for (var i = 0; i < original.Count; i++)
            {
                Covers(original[i]!, written[i]!, $"{name}[{i}]");
                // What the page engine added is written only when it was there: nothing new appears in an old document.
                var type = (string)written[i]!["type"]!;
                var added = new List<string> { "appearance" };
                if (type == "hero") added.AddRange(new[] { "eyebrow", "secondaryCta", "titleStyle", "media" });
                if (type == "ctaBanner") added.AddRange(new[] { "variant", "layout", "secondaryCta" });
                foreach (var key in added) Assert.False(written[i]!.AsObject().ContainsKey(key) && !original[i]!.AsObject().ContainsKey(key), $"{name}[{i}]: \"{key}\" appeared");
                if (type == "featureGrid")
                    foreach (var item in written[i]!["items"]!.AsArray())
                        foreach (var key in new[] { "badge", "link", "note" }) Assert.False(item!.AsObject().ContainsKey(key), $"{name}[{i}]: item \"{key}\" appeared");
            }
        }

        // Every value of the stored document is still there, unchanged; the writer may add nulls for fields it always had.
        private static void Covers(JsonNode? before, JsonNode? after, string at)
        {
            if (before == null) { Assert.Null(after); return; }
            switch (before)
            {
                case JsonObject o:
                    foreach (var (key, value) in o) Covers(value!, after![key]!, $"{at}.{key}");
                    break;
                case JsonArray a:
                    Assert.Equal(a.Count, after!.AsArray().Count);
                    for (var i = 0; i < a.Count; i++) Covers(a[i]!, after.AsArray()[i]!, $"{at}[{i}]");
                    break;
                default:
                    Assert.True(before.ToJsonString() == after?.ToJsonString(), $"{at}: {before.ToJsonString()} became {after?.ToJsonString()}");
                    break;
            }
        }

        // ── docs/about-page-myhub*.json: not seeds, but they must stay applicable ──────────

        [Theory]
        [InlineData("about-page-myhub.json")]
        [InlineData("about-page-myhub.pl.json")]
        public void The_MyHub_about_documents_in_docs_load_and_pass_the_save_rules(string file)
        {
            var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "docs", file)))!;
            var sections = JsonSerializer.Deserialize<List<Section>>(doc["sections"]!.ToJsonString(), SectionJson.Options)!;
            Assert.Null(SectionRules.Validate(sections));
            Assert.Equal("about", (string)doc["slug"]!);
            Assert.IsType<ColumnsSection>(sections[0]);
            var tour = Assert.Single(sections.OfType<VideoShowcaseSection>());
            Assert.Equal("tour", tour.AnchorId);
            Assert.Equal(3, sections.OfType<FeatureGridSection>().Single().Items.Count);
        }

        [Fact]
        public void The_current_seeds_pass_the_rules()
        {
            var showcase = ShowcaseContentSeed.BuildSections(
                new Cta { Label = "Book", Mode = CtaMode.BookCall, Target = ShowcaseContentSeed.BookingUrlPlaceholder }, new List<Guid>(), "/hero.png");
            Assert.Null(SectionRules.Validate(showcase));
        }
    }
}
