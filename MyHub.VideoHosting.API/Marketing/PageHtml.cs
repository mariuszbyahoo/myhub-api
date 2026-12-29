using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>
    /// The safe markup of author texts (see <see cref="RichTextSection"/>): elements built around ENCODED text, so
    /// nothing an author types can become a tag. Mirrored by the client's <c>render/prose.js</c>.
    /// </summary>
    public static class PageHtml
    {
        private static readonly Regex Token = new(@"\*\*([^\n]+?)\*\*|==([^\n]+?)==|\[([^\]\n]+)\]\(([^)\s]+)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex Bullet = new(@"^- +(.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex Numbered = new(@"^([0-9]{1,3})\. +(.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static IHtmlContent Inline(string? text, ICtaLinkResolver links)
        {
            var html = new HtmlContentBuilder();
            text ??= string.Empty;
            var at = 0;
            foreach (Match m in Token.Matches(text))
            {
                html.Append(text[at..m.Index]);
                at = m.Index + m.Length;
                if (m.Groups[1].Success) html.AppendHtml(Element("strong", m.Groups[1].Value));
                else if (m.Groups[2].Success) html.AppendHtml(Element("mark", m.Groups[2].Value));
                else if (links.Link(m.Groups[4].Value) is { } link) html.AppendHtml(Anchor(link, m.Groups[3].Value));
                else html.Append(m.Value); // not a link we would follow: shown as typed
            }
            html.Append(text[at..]);
            return html;
        }

        public static IHtmlContent Prose(string? text, ICtaLinkResolver links)
        {
            var html = new HtmlContentBuilder();
            foreach (var block in Regex.Split((text ?? string.Empty).Replace("\r\n", "\n"), "\n\n+").Select(b => b.Trim()).Where(b => b.Length > 0))
            {
                var lines = block.Split('\n').Select(l => l.Trim()).ToArray();
                if (lines.All(Bullet.IsMatch)) html.AppendHtml(List("ul", lines.Select(l => Bullet.Match(l).Groups[1].Value), links));
                else if (lines.All(Numbered.IsMatch))
                {
                    var list = List("ol", lines.Select(l => Numbered.Match(l).Groups[2].Value), links);
                    list.Attributes["start"] = int.Parse(Numbered.Match(lines[0]).Groups[1].Value).ToString();
                    html.AppendHtml(list);
                }
                else
                {
                    var p = new TagBuilder("p");
                    p.InnerHtml.AppendHtml(Inline(block, links));
                    html.AppendHtml(p);
                }
            }
            return html;
        }

        public static IHtmlContent Anchor(CtaLink link, string label, string? cssClass = null)
        {
            var a = Element("a", label);
            a.Attributes["href"] = link.Href;
            if (cssClass != null) a.Attributes["class"] = cssClass;
            if (link.IsExternal) { a.Attributes["target"] = "_blank"; a.Attributes["rel"] = "noopener noreferrer"; }
            return a;
        }

        /// <summary>The wrapper classes of a section's <see cref="SectionStyle"/>. Mirrored by the client's <c>render/blockClasses.js</c>.</summary>
        public static string BlockClasses(Section section, string prefix = "mk")
        {
            var c = new List<string> { prefix + "-block" };
            if (section.AnchorId != null) c.Add(prefix + "-anchor");
            var st = section.Appearance;
            if (st?.Background is { } bg && bg != SectionBackground.None)
                c.Add($"{prefix}-bg-" + (bg switch { SectionBackground.Card => "card", SectionBackground.Band => "band", _ => "accent" }));
            if (st?.Padding is { } pad && pad != SectionPadding.Normal) c.Add($"{prefix}-pad-" + (pad == SectionPadding.Compact ? "compact" : "spacious"));
            if (st?.Align is { } al) c.Add($"{prefix}-align-" + (al == SectionAlign.Center ? "center" : "left"));
            if (st?.Width is { } w && w != SectionWidth.Normal) c.Add($"{prefix}-w-" + (w == SectionWidth.Narrow ? "narrow" : "wide"));
            return string.Join(" ", c);
        }

        /// <summary>CSS grid template of a ratio preset ("3:2" -> "minmax(0,3fr) minmax(0,2fr)"). Only the four presets pass.</summary>
        public static string ColumnsTemplate(string ratio) =>
            ColumnsSection.CountFor(ratio) == 0 ? "minmax(0,1fr)" : string.Join(" ", ratio.Split(':').Select(n => $"minmax(0,{int.Parse(n)}fr)"));

        /// <summary>The preset of an instance that has chosen none: the platform's own branding, from the contract file the client reads too.
        /// It is the only place the default palette is named; no colour is written in the layout or the section partials.</summary>
        public const string DefaultPreset = "MyHub";

        /// <summary>The instance's branding tokens (preset + overrides) as CSS declarations for :root; the platform default preset when the
        /// instance has none. The same resolution as a page theme: one whitelist for both.</summary>
        public static string? BrandStyle(string? preset, IDictionary<string, string>? overrides)
        {
            var theme = new PageTheme { Preset = preset ?? DefaultPreset, Tokens = overrides == null ? null : new Dictionary<string, string>(overrides) };
            return ThemeStyle(theme);
        }

        /// <summary>The page theme as an inline style. The values passed <see cref="PageTheme.Resolve"/>.</summary>
        public static string? ThemeStyle(PageTheme? theme)
        {
            var variables = PageTheme.Resolve(theme);
            return variables.Count == 0 ? null : string.Join(";", variables.Select(v => $"{v.Key}:{v.Value}"));
        }

        private static TagBuilder List(string tag, IEnumerable<string> items, ICtaLinkResolver links)
        {
            var list = new TagBuilder(tag);
            foreach (var item in items)
            {
                var li = new TagBuilder("li");
                li.InnerHtml.AppendHtml(Inline(item, links));
                list.InnerHtml.AppendHtml(li);
            }
            return list;
        }

        private static TagBuilder Element(string tag, string text)
        {
            var element = new TagBuilder(tag);
            element.InnerHtml.Append(text);
            return element;
        }
    }

    /// <summary>What to show in a form after a plain HTML post: the errors with the typed values, or the thank-you text.</summary>
    public sealed record InquiryFormState(string SectionId, bool Sent, InquirySubmission Values, IReadOnlyDictionary<string, string> Errors);
}
