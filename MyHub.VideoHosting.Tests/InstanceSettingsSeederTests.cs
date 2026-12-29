using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Seed;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-140: the per-instance settings seed file (branding + entry notice), applied at startup,
    // seed-once with a version bump. Pure unit level: a real temp file, a stub ISettingsService.
    public class InstanceSettingsSeederTests : IDisposable
    {
        private const string AssetBase = "https://media.example.com";
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "kan140-" + Guid.NewGuid().ToString("N"));

        public InstanceSettingsSeederTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private sealed class StubSettings : ISettingsService
        {
            public MyHubSettingsModel Model { get; set; } = new();
            public List<MyHubSettingsModel> Updates { get; } = new();
            public MyHubSettingsModel Get() => Model;
            public Task Update(MyHubSettingsModel model)
            {
                Updates.Add(model);
                Model = model;
                return Task.CompletedTask;
            }
        }

        private string WriteSeed(string json)
        {
            var path = Path.Combine(_dir, "settings.seed.json");
            File.WriteAllText(path, json);
            return path;
        }

        private static Task<InstanceSeedOutcome> Apply(StubSettings settings, string? path, bool production = false) =>
            InstanceSettingsSeeder.ApplyAsync(settings, path, AssetBase, production, NullLogger.Instance);

        private const string CompleteNotice =
            """{"enabled":true,"title":{"en":"Before you enter","pl":"Zanim wejdziesz"},"body":{"en":"Body.","pl":"Tresc."},"acknowledgeLabel":{"en":"Enter","pl":"Wejdz"}}""";

        private static string Seed(int version, string? branding = null, string? notice = null)
        {
            var parts = new List<string> { $"\"seedVersion\":{version}" };
            if (branding != null) parts.Add($"\"branding\":{branding}");
            if (notice != null) parts.Add($"\"entryNotice\":{notice}");
            return "{" + string.Join(",", parts) + "}";
        }

        private const string StudioBranding = """{"siteName":"Studio","tokenOverrides":{"--c-gold":"#7c3aed"}}""";

        // ── no-ops ───────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task No_path_configured_is_a_no_op(string? path)
        {
            var settings = new StubSettings();

            Assert.Equal(InstanceSeedOutcome.NotConfigured, await Apply(settings, path, production: true));
            Assert.Empty(settings.Updates);
        }

        [Fact]
        public async Task A_missing_file_is_a_no_op_even_in_production()
        {
            var settings = new StubSettings();

            var outcome = await Apply(settings, Path.Combine(_dir, "absent.json"), production: true);

            Assert.Equal(InstanceSeedOutcome.FileMissing, outcome);
            Assert.Empty(settings.Updates);
        }

        // ── seed-once with a version bump ────────────────────────────────────────────

        [Fact]
        public async Task A_fresh_blob_gets_both_slices_and_the_stored_version_becomes_1()
        {
            var settings = new StubSettings();

            var outcome = await Apply(settings, WriteSeed(Seed(1, StudioBranding, CompleteNotice)), production: true);

            Assert.Equal(InstanceSeedOutcome.Applied, outcome);
            var written = Assert.Single(settings.Updates);
            Assert.Equal(1, written.InstanceSeedVersion);
            Assert.Equal("Studio", written.Branding.SiteName);
            Assert.Equal("#7c3aed", written.Branding.TokenOverrides["--c-gold"]);
            Assert.True(written.EntryNotice.Enabled);
            Assert.Equal("Zanim wejdziesz", written.EntryNotice.Title.Get("pl"));
        }

        [Fact]
        public async Task Same_version_writes_nothing_so_admin_edits_survive_a_restart()
        {
            var settings = new StubSettings();
            var path = WriteSeed(Seed(1, StudioBranding, CompleteNotice));
            await Apply(settings, path);

            // An admin renames the site in the panel, then the container restarts with the same file.
            settings.Model.Branding.SiteName = "Edited by admin";
            settings.Updates.Clear();

            Assert.Equal(InstanceSeedOutcome.UpToDate, await Apply(settings, path));
            Assert.Empty(settings.Updates);
            Assert.Equal("Edited by admin", settings.Model.Branding.SiteName);
        }

        [Fact]
        public async Task A_lower_file_version_than_stored_writes_nothing()
        {
            var settings = new StubSettings { Model = new MyHubSettingsModel { InstanceSeedVersion = 3 } };

            Assert.Equal(InstanceSeedOutcome.UpToDate, await Apply(settings, WriteSeed(Seed(2, StudioBranding))));
            Assert.Empty(settings.Updates);
        }

        [Fact]
        public async Task A_bumped_version_replaces_the_slices_wholesale()
        {
            var settings = new StubSettings();
            settings.Model.InstanceSeedVersion = 1;
            settings.Model.Branding.SiteName = "Edited by admin";
            settings.Model.Branding.LogoUrl = "/logo-old.svg";
            settings.Model.Branding.TokenOverrides["--c-primary"] = "#000000";

            var outcome = await Apply(settings, WriteSeed(Seed(2, """{"siteName":"Studio v2"}""")));

            Assert.Equal(InstanceSeedOutcome.Applied, outcome);
            var written = Assert.Single(settings.Updates);
            Assert.Equal(2, written.InstanceSeedVersion);
            Assert.Equal("Studio v2", written.Branding.SiteName);
            // Wholesale, not merged: nothing from the old slice survives.
            Assert.Null(written.Branding.LogoUrl);
            Assert.Empty(written.Branding.TokenOverrides);
        }

        [Fact]
        public async Task A_slice_absent_from_the_file_stays_untouched()
        {
            var settings = new StubSettings();
            settings.Model.Branding.SiteName = "Kept";
            settings.Model.CommentsEnabled = false;

            await Apply(settings, WriteSeed(Seed(1, notice: CompleteNotice)));

            var written = Assert.Single(settings.Updates);
            Assert.Equal("Kept", written.Branding.SiteName);
            Assert.False(written.CommentsEnabled);
            Assert.True(written.EntryNotice.Enabled);
        }

        // ── targeted changes: a bump that keeps the admin's edits ───────────────────

        private static string Migrating(int version, string migrations) =>
            $$"""{"seedVersion":{{version}},"branding":{"siteName":"From the file"},"entryNotice":{{CompleteNotice}},"seedMigrations":{{migrations}}}""";

        private static StubSettings SeededAndEdited(int version)
        {
            var settings = new StubSettings();
            settings.Model.InstanceSeedVersion = version;
            settings.Model.CommentsEnabled = false;
            settings.Model.Branding.SiteName = "Edited by admin";
            settings.Model.Branding.TokenOverrides["--c-primary"] = "#123456";
            settings.Model.Branding.Footer = new FooterModel { Cta = new FooterCta { Text = "Old", Url = "https://old.example" } };
            return settings;
        }

        private const string FooterOnly = """[{"version":5,"branding":{"footer":{"cta":{"url":"https://new.example"}}}}]""";

        [Fact]
        public async Task A_bump_with_a_targeted_change_touches_only_the_named_field()
        {
            var settings = SeededAndEdited(4);
            var expected = JsonNode.Parse(JsonSerializer.Serialize(settings.Model, SettingsJson.Options))!;
            expected["instanceSeedVersion"] = 5;
            expected["branding"]!["footer"]!["cta"]!["url"] = "https://new.example";

            Assert.Equal(InstanceSeedOutcome.Applied, await Apply(settings, WriteSeed(Migrating(5, FooterOnly)), production: true));

            var written = Assert.Single(settings.Updates);
            Assert.Equal(expected.ToJsonString(), JsonNode.Parse(JsonSerializer.Serialize(written, SettingsJson.Options))!.ToJsonString());
            Assert.Equal(InstanceSeedOutcome.UpToDate, await Apply(settings, WriteSeed(Migrating(5, FooterOnly)), production: true));
        }

        [Fact]
        public async Task A_fresh_instance_gets_the_full_slices_and_ignores_the_targeted_changes()
        {
            var settings = new StubSettings();

            await Apply(settings, WriteSeed(Migrating(5, FooterOnly)), production: true);

            var written = Assert.Single(settings.Updates);
            Assert.Equal(5, written.InstanceSeedVersion);
            Assert.Equal("From the file", written.Branding.SiteName);
            Assert.Null(written.Branding.Footer);
            Assert.True(written.EntryNotice.Enabled);
        }

        [Fact]
        public async Task Targeted_changes_above_the_stored_version_apply_in_order()
        {
            var settings = SeededAndEdited(2);

            await Apply(settings, WriteSeed(Migrating(5, """
                [{"version":5,"branding":{"siteName":"v5"}},{"version":4,"branding":{"siteName":"v4","footer":null}},{"version":2,"branding":{"tokenOverrides":null}}]
                """)), production: true);

            var written = Assert.Single(settings.Updates);
            Assert.Equal("v5", written.Branding.SiteName);
            Assert.Null(written.Branding.Footer);
            Assert.Equal("#123456", written.Branding.TokenOverrides["--c-primary"]);   // v2 was already in
        }

        [Fact]
        public async Task A_later_version_without_a_targeted_change_replaces_the_slices_again()
        {
            var settings = SeededAndEdited(4);

            await Apply(settings, WriteSeed(Migrating(6, FooterOnly)), production: true);

            Assert.Equal("From the file", Assert.Single(settings.Updates).Branding.SiteName);
        }

        // ── validation: fail-fast in Production, skip elsewhere ─────────────────────

        public static IEnumerable<object[]> InvalidSeeds() => new[]
        {
            new object[] { Seed(1, """{"tokenOverrides":{"--c-gold":"url(https://evil.example/x.png)"}}"""), BrandingPolicy.TokenInvalidCode },
            new object[] { Seed(1, """{"tokenOverrides":{"--c-made-up":"#ffffff"}}"""), BrandingPolicy.UnknownTokenCode },
            new object[] { Seed(1, """{"logoUrl":"https://foreign.example.net/logo.svg"}"""), BrandingPolicy.AssetUrlInvalidCode },
            new object[] { Seed(1, notice: """{"enabled":true,"title":{"en":"Only English"}}"""), EntryNoticePolicy.TranslationIncompleteCode },
            new object[] { "{ \"seedVersion\": 1, \"branding\": ", InstanceSettingsSeeder.JsonInvalidCode },
            new object[] { "null", InstanceSettingsSeeder.JsonInvalidCode },
            new object[] { Seed(0, StudioBranding), InstanceSettingsSeeder.VersionInvalidCode },
            new object[] { Migrating(5, """[{"version":6,"branding":{"siteName":"x"}}]"""), InstanceSettingsSeeder.MigrationInvalidCode },
            new object[] { Migrating(5, """[{"version":0,"branding":{"siteName":"x"}}]"""), InstanceSettingsSeeder.MigrationInvalidCode },
            new object[] { Migrating(5, """[{"version":5}]"""), InstanceSettingsSeeder.MigrationInvalidCode },
            new object[] { Migrating(5, """[{"version":5,"branding":{}},{"version":5,"branding":{}}]"""), InstanceSettingsSeeder.MigrationInvalidCode },
        };

        [Theory]
        [MemberData(nameof(InvalidSeeds))]
        public async Task An_invalid_file_throws_in_production(string json, string code)
        {
            var settings = new StubSettings();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(settings, WriteSeed(json), production: true));

            Assert.Contains(code, ex.Message);
            Assert.Empty(settings.Updates);
        }

        [Theory]
        [MemberData(nameof(InvalidSeeds))]
        public async Task An_invalid_file_is_skipped_outside_production(string json, string code)
        {
            _ = code;
            var settings = new StubSettings();
            var before = JsonSerializer.Serialize(settings.Model, SettingsJson.Options);

            Assert.Equal(InstanceSeedOutcome.Rejected, await Apply(settings, WriteSeed(json)));
            Assert.Empty(settings.Updates);
            // The cached instance was not mutated by the rejected merge.
            Assert.Equal(before, JsonSerializer.Serialize(settings.Model, SettingsJson.Options));
        }

        [Fact]
        public async Task A_rejected_bump_keeps_the_stored_version()
        {
            var settings = new StubSettings { Model = new MyHubSettingsModel { InstanceSeedVersion = 1 } };

            await Apply(settings, WriteSeed(Seed(2, """{"tokenOverrides":{"--c-gold":"url(x)"}}""")));

            Assert.Equal(1, settings.Model.InstanceSeedVersion);
        }

        [Theory]
        [InlineData("""{"logoUrl":"https://foreign.example.net/logo.svg"}""", BrandingPolicy.AssetUrlInvalidCode)]
        [InlineData("""{"siteName":{"not":"text"}}""", InstanceSettingsSeeder.JsonInvalidCode)]
        public async Task A_targeted_change_passes_the_same_validation(string change, string code)
        {
            var settings = SeededAndEdited(4);
            var seed = WriteSeed(Migrating(5, $$"""[{"version":5,"branding":{{change}}}]"""));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(settings, seed, production: true));

            Assert.Contains(code, ex.Message);
            Assert.Empty(settings.Updates);
            Assert.Equal("Edited by admin", settings.Model.Branding.SiteName);
        }

        // ── the committed example file ──────────────────────────────────────────────

        [Fact]
        public async Task The_committed_example_file_is_valid_and_keeps_the_notice_disabled()
        {
            var example = FindRepoFile(Path.Combine("deploy", "instance", "settings.seed.example.json"));
            var settings = new StubSettings();

            Assert.Equal(InstanceSeedOutcome.Applied, await Apply(settings, example, production: true));
            Assert.False(settings.Model.EntryNotice.Enabled);
        }

        private static string FindRepoFile(string relative)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException(relative);
        }

        // ── naming: an entry notice, never an age gate ──────────────────────────────

        [Fact]
        public void The_word_age_appears_in_no_identifier_of_the_seed_surface()
        {
            // Same rule as EntryNoticeSettingsTests: whole camel-case words only.
            var word = new Regex("(^|[a-z_])Age([A-Z_]|$)|^age([A-Z_]|$)", RegexOptions.CultureInvariant);
            var names = new List<string> { nameof(MyHubSettingsModel.InstanceSeedVersion) };
            foreach (var type in new[] { typeof(InstanceSettingsSeeder), typeof(InstanceSeedFile), typeof(InstanceSeedOutcome) })
            {
                names.Add(type.Name);
                names.AddRange(type.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(m => m.Name));
                names.AddRange(type.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                    .Select(f => (string)f.GetRawConstantValue()!));
            }

            foreach (var name in names)
            {
                Assert.DoesNotMatch(word, name);
                Assert.DoesNotContain("age-", name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
