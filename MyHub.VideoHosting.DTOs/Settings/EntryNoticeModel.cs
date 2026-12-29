using MyHub.VideoHosting.DTOs.Localization;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The per-instance ENTRY NOTICE: a screen shown before a visitor reaches the site, which they must
    /// acknowledge to continue — a disclaimer, a content warning, a legal notice. Neutral and content-agnostic
    /// on purpose. Lives in the jsonb settings blob like every other setting, so it needs NO migration.
    ///
    /// <para>
    /// ⚠ This is NOT age verification and must never be named or described as such. A self-declared
    /// acknowledgement satisfies no age-verification statute (KAN-107); a name implying otherwise would
    /// embed a compliance claim the feature does not deliver.
    /// </para>
    /// <para>
    /// Default <see cref="Enabled"/> = false, so an instance that never touched this setting behaves exactly
    /// as before. Admin-supplied text reaches the DOM, so the PUT path validates it
    /// (<see cref="EntryNoticePolicy"/>): <see cref="Body"/> is PLAIN TEXT — paragraphs are separated by
    /// blank lines and the client renders them as text nodes, never as HTML.
    /// </para>
    /// </summary>
    public class EntryNoticeModel
    {
        /// <summary>Whether visitors see the notice at all. Default false — existing instances are unchanged.</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>The notice heading, per language.</summary>
        public LocalizedText Title { get; set; } = new();

        /// <summary>The notice text, per language. PLAIN TEXT: paragraphs separated by blank lines, no markup
        /// (refused on write — see <see cref="EntryNoticePolicy.IsValidBody"/>).</summary>
        public LocalizedText Body { get; set; } = new();

        /// <summary>The label of the button that acknowledges the notice and enters the site.</summary>
        public LocalizedText AcknowledgeLabel { get; set; } = new();

        /// <summary>The label of the decline button. <c>null</c> = no decline button is shown.</summary>
        public LocalizedText? DeclineLabel { get; set; }

        /// <summary>
        /// Where declining sends the visitor: an absolute https:// URL or a rooted relative path.
        /// <c>null</c> = the client's bare page carrying the notice text.
        /// </summary>
        public string? DeclineRedirectUrl { get; set; }

        /// <summary>The notice revision. The client remembers which version a visitor acknowledged, so
        /// bumping this re-prompts every visitor.</summary>
        public int Version { get; set; } = 1;
    }
}
