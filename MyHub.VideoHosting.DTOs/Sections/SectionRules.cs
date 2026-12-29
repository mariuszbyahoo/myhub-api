using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// Validation of a whole document on save, embeds excepted (<see cref="EmbedRules"/> needs the instance's
    /// allow-list). Newer types are checked field by field. Older ones only for unsafe URL schemes: their drafts may
    /// hold blanks and must keep saving.
    /// </summary>
    public static class SectionRules
    {
        private static readonly Dictionary<Type, string> TypeNames = typeof(Section)
            .GetCustomAttributes<JsonDerivedTypeAttribute>().ToDictionary(a => a.DerivedType, a => (string)a.TypeDiscriminator!);

        private static readonly Regex CurrencyCode = new(@"^[A-Z]{3}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public const decimal MaxPrice = 1_000_000m;
        public const int MaxLessonsPerPage = 300;

        /// <summary>The wire names of every section type, in declaration order.</summary>
        public static IReadOnlyCollection<string> AllTypes => TypeNames.Values;

        public const int MaxBlocksPerColumn = 12;
        public const int MaxBlocksPerColumnsSection = 24;

        /// <summary>Returns null when the document may be saved, else a message that names the section.</summary>
        public static string? Validate(IReadOnlyList<Section> sections)
        {
            var anchors = new HashSet<string>(StringComparer.Ordinal);
            int offers = 0, lessons = 0;
            for (var i = 0; i < sections.Count; i++)
            {
                var s = sections[i];
                if (s == null) return $"Section {i}: must not be null.";
                var error = Check(() => ValidateOne(s));
                // Anchors, the one course offer and the lesson limit count the whole tree: a block in a column is on the page.
                foreach (var each in SectionTree.Flatten(new[] { s }))
                {
                    if (error != null) break;
                    if (each.AnchorId != null)
                    {
                        if (!LinkRules.IsAnchor(each.AnchorId)) error = "anchorId may contain only a-z, 0-9, - and _ (max 64).";
                        else if (!anchors.Add(each.AnchorId)) error = $"anchorId \"{each.AnchorId}\" is already used on this page.";
                    }
                    if (error == null && each is CourseOfferSection && ++offers > 1) error = "a page can have only one course offer.";
                    if (error == null && each is CurriculumSection c && (lessons += c.Parts.Sum(p => p.Lessons.Count)) > MaxLessonsPerPage)
                        error = $"a page can have at most {MaxLessonsPerPage} lessons.";
                }
                if (error != null) return $"Section {i} ({TypeNames[s.GetType()]}): {error}";
            }
            return TileRules.Validate(SectionTree.Flatten(sections));
        }

        private static void ValidateOne(Section section)
        {
            switch (section)
            {
                case HeroSection s:
                    Text("badge", s.Badge, 40);
                    Text("priceLabel", s.PriceLabel, 60);
                    Text("titleSecondLine", s.TitleSecondLine, 200);
                    if (s.OverlayStrength is < 0 or > 100) Fail("overlayStrength must be between 0 and 100.");
                    NotUnsafe("backgroundImageKey", s.BackgroundImageKey, image: true);
                    NotUnsafe("cta.target", s.Cta?.Target);
                    Text("eyebrow", s.Eyebrow, 60);
                    if (s.SecondaryCta != null) StrictCta(s.SecondaryCta, "secondaryCta", sitePathOk: true);
                    if (s.Media != null)
                    {
                        if (!LinkRules.IsImage(s.Media.ImageUrl)) Fail("media.imageUrl " + LinkRules.ImageMessage);
                        Required("media.alt", s.Media.Alt, 200);
                    }
                    break;
                case CtaBannerSection s:
                    NotUnsafe("cta.target", s.Cta?.Target);
                    if (s.SecondaryCta != null) StrictCta(s.SecondaryCta, "secondaryCta", sitePathOk: true);
                    break;
                case FeatureGridSection s:
                    foreach (var item in s.Items ?? new())
                    {
                        if (item == null) continue;
                        Text("badge", item.Badge, FeatureItem.MaxBadgeLength);
                        Text("note", item.Note, FeatureItem.MaxNoteLength);
                        if (item.Link != null)
                        {
                            if (!LinkRules.IsLink(item.Link.Url)) Fail("link.url " + LinkRules.LinkMessage);
                            Required("link.label", item.Link.Label, 80);
                        }
                    }
                    break;
                case ColumnsSection s: ValidateColumns(s); break;
                case LibraryPreviewSection s:
                    Text("heading", s.Heading, 200);
                    if (s.Count < LibraryPreviewSection.MinCount || s.Count > LibraryPreviewSection.MaxCount)
                        Fail($"count must be between {LibraryPreviewSection.MinCount} and {LibraryPreviewSection.MaxCount}.");
                    break;
                case ImageSection s:
                    if (!LinkRules.IsImage(s.ImageUrl)) Fail("imageUrl " + LinkRules.ImageMessage);
                    Required("alt", s.Alt, 200);
                    Text("caption", s.Caption, 300);
                    break;
                case PricingSection s:
                    foreach (var t in s.Tiers ?? new()) NotUnsafe("cta.target", t?.Cta?.Target);
                    break;
                case FooterSection s:
                    foreach (var l in (s.Columns ?? new()).SelectMany(c => c?.Links ?? new())) NotUnsafe("link url", l?.Url);
                    break;
                case LogoStripSection s:
                    foreach (var l in s.Logos ?? new()) { NotUnsafe("logo url", l?.Url); NotUnsafe("logo imageUrl", l?.ImageUrl, image: true); }
                    break;
                case GallerySection s:
                    foreach (var g in s.Images ?? new()) NotUnsafe("imageUrl", g?.ImageUrl, image: true);
                    break;
                case TestimonialsSection s:
                    foreach (var t in s.Items ?? new()) Text("meta", t?.Meta, 120);
                    break;

                case CalloutSection s:
                    Text("icon", s.Icon, 8);
                    Required("heading", s.Heading, 200);
                    Text("body", s.Body, 2000);
                    Texts("items", s.Items, 0, 12, 200);
                    if (string.IsNullOrWhiteSpace(s.Body) && s.Items.Count == 0) Fail("body or at least one item is required.");
                    break;
                case CourseOfferSection s:
                    Required("courseName", s.CourseName, 150);
                    Required("courseDescription", s.CourseDescription, 500);
                    Price("price", s.Price, required: true);
                    Currency(s.Currency);
                    Price("regularPrice", s.RegularPrice);
                    Price("lowestPrice30Days", s.LowestPrice30Days);
                    if (s.RegularPrice != null && s.RegularPrice <= s.Price) Fail("regularPrice must be greater than price.");
                    if (s.RegularPrice != null && s.LowestPrice30Days == null) Fail("lowestPrice30Days is required when regularPrice is set.");
                    Texts("features", s.Features, 0, 20, 200);
                    Text("note", s.Note, 300);
                    StrictCta(s.Cta);
                    break;
                case InstructorSection s:
                    Text("heading", s.Heading, 200);
                    Required("name", s.Name, 120);
                    Text("role", s.Role, 120);
                    Required("bio", s.Bio, 3000);
                    if (!string.IsNullOrEmpty(s.ImageUrl) && !LinkRules.IsImage(s.ImageUrl)) Fail("imageUrl " + LinkRules.ImageMessage);
                    Text("imageAlt", s.ImageAlt, 200);
                    Texts("highlights", s.Highlights, 0, 8, 200);
                    Each("links", s.Links, 0, 8, l =>
                    {
                        Required("label", l.Label, 60);
                        if (!LinkRules.IsLink(l.Url)) Fail("url " + LinkRules.LinkMessage);
                    });
                    break;
                case CurriculumSection s:
                    Text("heading", s.Heading, 200);
                    Text("summary", s.Summary, 500);
                    Each("parts", s.Parts, 1, 50, p =>
                    {
                        Required("title", p.Title, 200);
                        Text("description", p.Description, 500);
                        Each("lessons", p.Lessons, 0, 100, l =>
                        {
                            Required("title", l.Title, 200);
                            if (l.DurationMinutes is < 1 or > 1440) Fail("durationMinutes must be between 1 and 1440.");
                        });
                    });
                    break;
                case FactsRowSection s:
                    Each("items", s.Items, 1, 6, f => { Text("label", f.Label, 60); Required("text", f.Text, 120); });
                    break;
                case CardGridSection s:
                    if (s.Columns is < 1 or > 3) Fail("columns must be between 1 and 3.");
                    Each("cards", s.Cards, 1, 24, c =>
                    {
                        Required("heading", c.Heading, 200);
                        Texts("items", c.Items, 0, 20, 300);
                        Text("note", c.Note, 500);
                    });
                    break;
                case PriceTiersSection s:
                    Text("heading", s.Heading, 200);
                    Text("note", s.Note, 500);
                    Each("tiers", s.Tiers, 1, 12, t =>
                    {
                        Required("label", t.Label, 120);
                        if (t.MinPeople is < 1 or > 1000) Fail("minPeople must be between 1 and 1000.");
                        Price("price", t.Price, required: true);
                        Currency(t.Currency);
                        Text("suffix", t.Suffix, 60);
                    });
                    break;
                case SectionBandSection s: Required("title", s.Title, 120); break;
                case InquiryFormSection s: InquiryRules.ValidateConfig(s); break;
            }
        }

        // ── Building blocks. They throw, so a rule reads as a list of statements; Check turns it into the message. ──

        internal sealed class RuleException : Exception { public RuleException(string message) : base(message) { } }

        internal static void Fail(string message) => throw new RuleException(message);

        private static string? Check(Action rule)
        {
            try { rule(); return null; }
            catch (RuleException e) { return e.Message; }
        }

        internal static void Text(string name, string? value, int max)
        {
            if (value?.Length > max) Fail($"{name} must be at most {max} characters.");
        }

        internal static void Required(string name, string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) Fail($"{name} is required.");
            Text(name, value, max);
        }

        internal static void Texts(string name, List<string>? values, int min, int maxCount, int maxLength) =>
            Each(name, values, min, maxCount, v => Required("text", v, maxLength));

        private static void Each<T>(string name, List<T>? items, int min, int max, Action<T> rule) where T : class
        {
            if (items == null || items.Count < min || items.Count > max) Fail($"{name} must have {min} to {max} entries.");
            for (var i = 0; i < items!.Count; i++)
            {
                if (items[i] == null) Fail($"{name}[{i}] must not be null.");
                var item = items[i];
                var error = Check(() => rule(item));
                if (error != null) Fail($"{name}[{i}]: {error}");
            }
        }

        private static void Price(string name, decimal? value, bool required = false)
        {
            if (value == null) { if (required) Fail($"{name} is required."); return; }
            if (value < 0 || value > MaxPrice) Fail($"{name} must be between 0 and {MaxPrice:0}.");
            if (decimal.Round(value.Value, 2) != value) Fail($"{name} can have at most 2 decimal places.");
        }

        private static void Currency(string? code)
        {
            if (code == null || !CurrencyCode.IsMatch(code)) Fail("currency must be a 3-letter code such as PLN.");
        }

        private static void NotUnsafe(string name, string? url, bool image = false)
        {
            if (LinkRules.IsUnsafe(url, image)) Fail($"{name} has an unsafe scheme.");
        }

        private static void StrictCta(Cta? cta, string name = "cta", bool sitePathOk = false)
        {
            if (cta == null) Fail($"{name} is required.");
            Required($"{name}.label", cta!.Label, 80);
            if (cta.Mode is CtaMode.ExternalUrl or CtaMode.BookCall)
            {
                if (sitePathOk ? !LinkRules.IsLink(cta.Target) : !LinkRules.IsHttpUrl(cta.Target)) Fail($"{name}.target " + (sitePathOk ? LinkRules.LinkMessage : LinkRules.HttpMessage));
            }
            if (cta.Mode == CtaMode.ScrollToSection && !LinkRules.IsAnchor(cta.SectionAnchor)) Fail($"{name}.sectionAnchor is not a valid anchor.");
        }

        private static void ValidateColumns(ColumnsSection s)
        {
            var expected = ColumnsSection.CountFor(s.Ratio);
            if (expected == 0) Fail($"ratio must be one of: {string.Join(", ", ColumnsSection.Ratios)}.");
            if (s.Columns == null || s.Columns.Count != expected) Fail($"ratio {s.Ratio} needs exactly {expected} columns.");
            var total = 0;
            for (var c = 0; c < s.Columns!.Count; c++)
            {
                var column = s.Columns[c];
                if (column?.Blocks == null) Fail($"columns[{c}] must hold a blocks list.");
                if (column!.Blocks.Count > MaxBlocksPerColumn) Fail($"columns[{c}] can hold at most {MaxBlocksPerColumn} blocks.");
                total += column.Blocks.Count;
                for (var b = 0; b < column.Blocks.Count; b++)
                {
                    var block = column.Blocks[b];
                    if (block == null) Fail($"columns[{c}].blocks[{b}] must not be null.");
                    if (block is ColumnsSection) Fail($"columns[{c}].blocks[{b}]: columns cannot be nested inside columns.");
                    var error = Check(() => ValidateOne(block!));
                    if (error != null) Fail($"columns[{c}].blocks[{b}] ({TypeNames[block!.GetType()]}): {error}");
                }
            }
            if (total > MaxBlocksPerColumnsSection) Fail($"a columns section can hold at most {MaxBlocksPerColumnsSection} blocks.");
        }
    }
}
