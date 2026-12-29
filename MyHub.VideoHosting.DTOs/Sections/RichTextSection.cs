namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// A prose block: an optional heading plus a body of author text. A blank line separates paragraphs; a paragraph
    /// whose lines all start with "- " or "1. " is a list. Inline: **bold**, ==highlight==, [label](link).
    /// Both renderers turn this into elements around encoded text, never into raw HTML.
    /// </summary>
    public class RichTextSection : Section
    {
        public string? Heading { get; set; }
        public string Body { get; set; } = string.Empty;
    }
}
