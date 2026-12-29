using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The shared bilingual primitive — <see cref="LocalizedText"/> and <see cref="LanguagePolicy"/> —
    /// on its own, away from announcements.
    ///
    /// <para>
    /// Its own file on purpose: this is the type the Section Engine's bilingual work (KAN-91/92 → B1) will
    /// reuse across ten section types, so the rules that matter — resolution order, "a blank is an ABSENT
    /// translation", settings validation — must be pinned somewhere that does not read as being about
    /// announcements. Announcements are simply where it is first applied.
    /// </para>
    /// <para>
    /// Grouped as the ticket asks: normal path first, then the edge cases.
    /// </para>
    /// </summary>
    public class LocalizationPolicyTests
    {
        // ── normal path: resolution ──────────────────────────────────────────────────

        [Fact]
        public void The_requested_language_wins_when_it_is_there()
        {
            var text = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };

            Assert.Equal("Planowana przerwa", text.Resolve("pl", "en"));
            Assert.Equal("Planned downtime", text.Resolve("en", "en"));
        }

        [Fact]
        public void A_missing_language_falls_back_to_the_default_rather_than_failing()
        {
            // The rule that makes a legacy row readable: no Polish yet, so a Polish reader sees English.
            // This DELIBERATELY differs from the Section Engine pages, where a missing language 404s —
            // an announcement popup is transient and authenticated, and an English notice beats an empty
            // modal. Do not "fix" this to match the pages behaviour.
            var legacy = LocalizedText.For("en", "Planned downtime");

            Assert.Equal("Planned downtime", legacy.Resolve("pl", "en"));
        }

        [Fact]
        public void Resolve_never_returns_null_and_never_throws()
        {
            // /active must not be able to 500 over a row somebody hand-edited.
            Assert.Equal(string.Empty, new LocalizedText().Resolve("pl", "en"));
            Assert.Equal(string.Empty, new LocalizedText().Resolve(null, null));
            Assert.Equal(string.Empty, LocalizedText.For("en", null).Resolve("en", "en"));
        }

        [Fact]
        public void With_neither_the_requested_nor_the_default_language_ANY_text_beats_a_blank()
        {
            // Only reachable from a hand-edited row, and the ordering is by key so the choice is stable
            // across calls rather than dependent on dictionary enumeration order.
            var odd = new LocalizedText { ["de"] = "Wartung", ["fr"] = "Maintenance" };

            Assert.Equal("Wartung", odd.Resolve("pl", "en"));
        }

        // ── edge cases: what counts as "present" ─────────────────────────────────────

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void A_BLANK_is_an_absent_translation_not_a_present_one(string? blank)
        {
            // Load-bearing for "never invent a translation": if a blank counted as present, the write-path
            // completeness check could be satisfied with a space bar and every row would read as translated.
            var text = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = blank };

            Assert.False(text.Has("pl"));
            Assert.Null(text.Get("pl"));
            Assert.Equal("Planned downtime", text.Resolve("pl", "en"));
        }

        [Fact]
        public void IsEmpty_is_true_only_when_NO_language_has_text()
        {
            Assert.True(new LocalizedText().IsEmpty);
            Assert.True(new LocalizedText { ["en"] = "  ", ["pl"] = "" }.IsEmpty);
            Assert.False(new LocalizedText { ["en"] = "t", ["pl"] = "" }.IsEmpty);
        }

        [Fact]
        public void Lookups_survive_a_hand_edited_uppercase_key()
        {
            // The store is jsonb an operator can edit and the migration wraps legacy values verbatim, so
            // "EN" is reachable without ever passing through the API. Resolving it beats an empty modal.
            var handEdited = new LocalizedText { ["EN"] = "Planned downtime" };

            Assert.Equal("Planned downtime", handEdited.Resolve("en", "en"));
        }

        [Fact]
        public void Normalized_lowercases_keys_trims_on_request_and_drops_blanks()
        {
            var messy = new LocalizedText { ["EN"] = "  Title  ", ["pl"] = "   ", ["de"] = "Titel" };

            var trimmed = messy.Normalized(trimValues: true);

            Assert.Equal("Title", trimmed["en"]);
            Assert.Equal("Titel", trimmed["de"]);
            // The blank is GONE, not stored as "" — an empty Polish value would read as translated forever.
            Assert.False(trimmed.ContainsKey("pl"));

            // Markdown bodies keep their whitespace: leading indentation is content, not a paste artefact.
            Assert.Equal("  Title  ", messy.Normalized()["en"]);
        }

        // ── the settings slice ───────────────────────────────────────────────────────

        [Fact]
        public void The_defaults_are_bilingual_with_English_as_the_fallback()
        {
            var fresh = new MyHubSettingsModel();

            Assert.Equal(new[] { "en", "pl" }, fresh.SupportedLanguages);
            Assert.Equal("en", fresh.DefaultLanguage);
            Assert.Null(LanguagePolicy.Validate(fresh));
        }

        [Theory]
        [InlineData(new string[0], "en", LanguagePolicy.LanguagesRequiredCode)]
        [InlineData(new[] { "EN", "pl" }, "pl", LanguagePolicy.LanguageCodeInvalidCode)]
        [InlineData(new[] { "eng", "pl" }, "pl", LanguagePolicy.LanguageCodeInvalidCode)]
        [InlineData(new[] { "en", "en" }, "en", LanguagePolicy.LanguageCodeInvalidCode)]
        [InlineData(new[] { "en", "pl" }, "de", LanguagePolicy.DefaultLanguageNotSupportedCode)]
        [InlineData(new[] { "en", "pl" }, "", LanguagePolicy.LanguageCodeInvalidCode)]
        public void An_invalid_language_configuration_is_refused_with_its_own_code(
            string[] supported, string @default, string expected)
        {
            // Codes, not coercion: an operator who typed "EN" must SEE the refusal. Silently lowercasing it
            // would put a second spelling of the same language into a jsonb key nobody reads back.
            var model = new MyHubSettingsModel { SupportedLanguages = supported, DefaultLanguage = @default };

            Assert.Equal(expected, LanguagePolicy.Validate(model));
        }

        [Fact]
        public void A_garbage_settings_blob_still_resolves_to_something_usable()
        {
            // Validate guards the PUT path, but the settings row is jsonb that provisioning writes
            // directly — so a broken list is reachable without passing through the controller, and every
            // read surface still has to answer something. Same defensive split as WebAnalyticsPolicy.
            var broken = new MyHubSettingsModel { SupportedLanguages = new[] { "", "ENGLISH" }, DefaultLanguage = "!!" };

            Assert.Equal("en", LanguagePolicy.DefaultLanguage(broken));
            Assert.Equal(new[] { "en" }, LanguagePolicy.SupportedLanguages(broken).ToArray());
            Assert.Equal("en", LanguagePolicy.ResolveRequested(broken, "pl"));
        }

        [Theory]
        [InlineData("pl", "pl")]
        [InlineData("PL", "pl")]
        [InlineData("  pl  ", "pl")]
        [InlineData("de", "en")]   // configured? no -> the instance default, not a refusal
        [InlineData("", "en")]
        [InlineData(null, "en")]
        public void A_requested_language_is_normalized_then_checked_against_the_configured_set(
            string? requested, string expected)
        {
            Assert.Equal(expected, LanguagePolicy.ResolveRequested(new MyHubSettingsModel(), requested));
        }

        // ── round-trips ──────────────────────────────────────────────────────────────

        [Fact]
        public void A_LocalizedText_round_trips_through_the_API_serializer_unchanged()
        {
            // Web defaults, exactly as MVC's AddControllers() configures them. The risk this pins is the
            // DICTIONARY KEY POLICY: language codes are DATA, and a camelCasing policy applied to keys
            // would quietly rename them.
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var original = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa" };

            var json = JsonSerializer.Serialize(original, options);
            var back = JsonSerializer.Deserialize<LocalizedText>(json, options)!;

            Assert.Equal("""{"en":"Planned downtime","pl":"Planowana przerwa"}""", json);
            Assert.Equal("Planned downtime", back["en"]);
            Assert.Equal("Planowana przerwa", back["pl"]);
            // …and the deserialized instance is still case-insensitive (the parameterless ctor ran).
            Assert.Equal("Planowana przerwa", back["PL"]);
        }

        [Fact]
        public void An_empty_map_round_trips_as_an_empty_object_not_as_null()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

            Assert.Equal("{}", JsonSerializer.Serialize(new LocalizedText(), options));
            Assert.True(JsonSerializer.Deserialize<LocalizedText>("{}", options)!.IsEmpty);
        }

        [Fact]
        public async Task A_LocalizedText_round_trips_through_EF_unchanged()
        {
            // Through the REAL value converter configured on Announcement.Title/BodyMarkdown, written by
            // one DbContext and read by a second one, so nothing is served out of the first context's
            // identity map. The jsonb column TYPE itself is Postgres-only and is covered by the migration
            // test in the integration suite; what is at stake here is the converter.
            var name = $"localized-roundtrip-{Guid.NewGuid():N}";
            var id = Guid.NewGuid();
            var original = new LocalizedText { ["en"] = "Planned downtime", ["pl"] = "Planowana przerwa — 02:00" };

            using (var write = NewDb(name))
            {
                write.Announcements.Add(new Announcement
                {
                    Id = id,
                    Title = original,
                    BodyMarkdown = LocalizedText.For("en", "Sunday."),
                    PublishFromUtc = DateTime.UtcNow,
                    CreatedAtUtc = DateTime.UtcNow
                });
                await write.SaveChangesAsync();
            }

            using var read = NewDb(name);
            var reloaded = await read.Announcements.AsNoTracking().SingleAsync(a => a.Id == id);

            Assert.Equal(2, reloaded.Title.Count);
            Assert.Equal("Planned downtime", reloaded.Title["en"]);
            // Non-ASCII survives: an em dash and the Polish diacritics are the obvious thing an encoding
            // slip would mangle.
            Assert.Equal("Planowana przerwa — 02:00", reloaded.Title["pl"]);
            // The un-translated field stays un-translated — nothing filled it in on the way through.
            Assert.False(reloaded.BodyMarkdown.Has("pl"));
        }

        [Fact]
        public async Task An_edit_that_only_changes_ONE_language_is_actually_persisted()
        {
            // The ValueComparer's job. LocalizedText is a mutable Dictionary, so without a comparer EF
            // snapshots it by REFERENCE and an in-place edit is saved as "unchanged" — silently dropped.
            var name = $"localized-comparer-{Guid.NewGuid():N}";
            var id = Guid.NewGuid();

            using (var write = NewDb(name))
            {
                write.Announcements.Add(new Announcement
                {
                    Id = id,
                    Title = LocalizedText.For("en", "Planned downtime"),
                    BodyMarkdown = LocalizedText.For("en", "Sunday."),
                    PublishFromUtc = DateTime.UtcNow,
                    CreatedAtUtc = DateTime.UtcNow
                });
                await write.SaveChangesAsync();
            }

            using (var translate = NewDb(name))
            {
                var row = await translate.Announcements.SingleAsync(a => a.Id == id);
                row.Title["pl"] = "Planowana przerwa";   // MUTATED IN PLACE, not reassigned
                await translate.SaveChangesAsync();
            }

            using var read = NewDb(name);
            Assert.Equal("Planowana przerwa",
                (await read.Announcements.AsNoTracking().SingleAsync(a => a.Id == id)).Title["pl"]);
        }

        // ── the write-path completeness rule ─────────────────────────────────────────

        [Fact]
        public void A_complete_request_has_nothing_missing()
        {
            var request = new UpsertAnnouncementRequest
            {
                Title = new LocalizedText { ["en"] = "t", ["pl"] = "t" },
                BodyMarkdown = new LocalizedText { ["en"] = "b", ["pl"] = "b" }
            };

            Assert.Empty(AnnouncementTranslationPolicy.FindMissing(request, new[] { "en", "pl" }));
        }

        [Fact]
        public void Every_missing_pair_is_named_field_then_language()
        {
            var request = new UpsertAnnouncementRequest
            {
                Title = LocalizedText.For("en", "t"),
                BodyMarkdown = LocalizedText.For("pl", "b")
            };

            var missing = AnnouncementTranslationPolicy.FindMissing(request, new[] { "en", "pl" });

            Assert.Equal(2, missing.Count);
            Assert.Equal(("title", "pl"), (missing[0].Field, missing[0].Language));
            Assert.Equal(("bodyMarkdown", "en"), (missing[1].Field, missing[1].Language));
        }

        [Fact]
        public void A_field_with_NOTHING_in_it_is_not_reported_as_an_incomplete_translation()
        {
            // The controller answers that with the pre-existing title-required / body-markdown-required
            // codes, which the panel already renders on the field. "All languages are missing" would be a
            // less useful message than "you left this blank".
            var request = new UpsertAnnouncementRequest
            {
                Title = new LocalizedText(),
                BodyMarkdown = new LocalizedText { ["en"] = "b", ["pl"] = "b" }
            };

            Assert.Empty(AnnouncementTranslationPolicy.FindMissing(request, new[] { "en", "pl" }));
        }

        private static AppDbContext NewDb(string name) =>
            new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(name)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics
                    .InMemoryEventId.TransactionIgnoredWarning))
                .Options);
    }
}
