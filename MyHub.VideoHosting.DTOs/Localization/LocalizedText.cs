using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Localization
{
    /// <summary>
    /// One piece of authored text in every language the instance publishes: lowercase ISO 639-1 language
    /// code → value. Serialized as a plain JSON object (<c>{"en":"Hello","pl":"Cześć"}</c>) and stored in a
    /// single jsonb column.
    ///
    /// <para>
    /// A DICTIONARY rather than a fixed <c>{ En, Pl }</c> record, and that is the whole design decision:
    /// the implementation cost is the same, but a third language is then a settings change
    /// (<c>MyHubSettingsModel.SupportedLanguages</c>) instead of a schema migration plus a sweep through
    /// every DTO, every projection and every validator. The set of languages is instance configuration, so
    /// it must not be baked into a type.
    /// </para>
    /// <para>
    /// Lives in <c>DTOs.Localization</c>, deliberately NOT in <c>DTOs.Announcements</c>: announcements are
    /// simply the first two-field surface to need it, and the Section Engine's bilingual work reuses this
    /// exact type. A primitive that lived inside the first feature to want it would have to be moved (or,
    /// worse, copied) by the second.
    /// </para>
    /// <para>
    /// Lookups are ORDINAL-CASE-INSENSITIVE. Writes are normalized to lowercase by
    /// <see cref="LanguagePolicy.NormalizeCode"/>, but the store is jsonb an operator can hand-edit and the
    /// migration wraps legacy rows verbatim, so <c>"EN"</c> is reachable without passing through the API.
    /// Resolving it to the same value as <c>"en"</c> is better than showing a reader an empty modal.
    /// </para>
    /// </summary>
    public sealed class LocalizedText : Dictionary<string, string?>
    {
        /// <summary>Case-insensitive by construction — see the type remarks.</summary>
        public LocalizedText() : base(StringComparer.OrdinalIgnoreCase) { }

        /// <summary>Copy an existing map (used by the seeder and by the tests).</summary>
        public LocalizedText(IDictionary<string, string?> source)
            : base(source ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase) { }

        /// <summary>
        /// Shorthand for the common "one language so far" case — what the seeder and the migration
        /// produce for content that has not been translated yet.
        /// </summary>
        public static LocalizedText For(string language, string? value)
            => new() { [LanguagePolicy.NormalizeCode(language)] = value };

        /// <summary>
        /// The value for <paramref name="language"/>, or NULL when this map has nothing usable for it.
        /// Whitespace counts as nothing: a hand-edited <c>""</c> is an absent translation, not a
        /// deliberately blank title.
        /// </summary>
        public string? Get(string? language)
            => !string.IsNullOrWhiteSpace(language)
               && TryGetValue(language!, out var value)
               && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;

        /// <summary>TRUE when this map carries usable (non-blank) text for <paramref name="language"/>.</summary>
        public bool Has(string? language) => Get(language) != null;

        /// <summary>TRUE when no language carries usable text — i.e. nothing was authored at all.</summary>
        public bool IsEmpty => Values.All(string.IsNullOrWhiteSpace);

        /// <summary>
        /// READ-PATH resolution, and it never fails: the requested language, else
        /// <paramref name="defaultLanguage"/>, else any language that has text, else the empty string.
        ///
        /// <para>
        /// The falling-back is deliberate and is NOT the rule the public Section Engine pages use, where a
        /// missing language 404s. Different surface: an announcement popup is transient, authenticated, has
        /// no SEO or duplicate-content exposure, and showing a Polish reader an English maintenance notice
        /// beats showing them an empty modal. Do not "fix" this to match the pages behaviour.
        /// </para>
        /// <para>
        /// The last resort — "any language that has text" — covers the row a hand-edit left with neither
        /// the requested language nor the configured default. Ordered by key so the choice is stable across
        /// calls rather than dependent on dictionary enumeration order.
        /// </para>
        /// </summary>
        public string Resolve(string? language, string? defaultLanguage)
            => Get(language)
               ?? Get(defaultLanguage)
               ?? this.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                      .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                      .Select(kv => kv.Value)
                      .FirstOrDefault()
               ?? string.Empty;

        /// <summary>
        /// A copy with every key normalized (lowercased, trimmed) and every blank value DROPPED, so an
        /// admin panel that posts <c>{"en":"t","pl":""}</c> stores an absent Polish translation rather than
        /// an empty one. "Never invent a translation" is enforced here as well as in the migration: an
        /// empty string would satisfy a naive presence check forever.
        /// </summary>
        /// <param name="trimValues">
        /// TRUE for a single-line field such as a title, where surrounding whitespace is always a paste
        /// artefact. FALSE — the default — for markdown bodies, whose leading indentation is content.
        /// </param>
        public LocalizedText Normalized(bool trimValues = false)
        {
            var normalized = new LocalizedText();
            foreach (var (key, value) in this)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
                normalized[LanguagePolicy.NormalizeCode(key)] = trimValues ? value!.Trim() : value;
            }
            return normalized;
        }

        /// <summary>
        /// The options both the EF value converter and the tests use, so what is written to jsonb and what
        /// is read back are the same shape. Web defaults for consistency with
        /// <c>SettingsJson</c>/<c>SectionJson</c>; the dictionary KEYS are language codes and are
        /// deliberately left alone (no DictionaryKeyPolicy) — they are data, not C# property names.
        /// </summary>
        public static readonly JsonSerializerOptions StorageOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };
    }
}
