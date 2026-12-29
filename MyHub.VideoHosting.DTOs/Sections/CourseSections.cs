using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    // The blocks of a course sales page. Limits are in SectionRules.

    /// <summary>A break between two blocks.</summary>
    public class SeparatorSection : Section
    {
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public SeparatorStyle Style { get; set; }
    }

    public enum SeparatorStyle { Stars, Line }

    /// <summary>A framed box: guarantee, access terms, a note or a warning.</summary>
    public class CalloutSection : Section
    {
        public CalloutVariant Variant { get; set; } = CalloutVariant.Info;
        public string? Icon { get; set; }
        public string Heading { get; set; } = string.Empty;
        public string? Body { get; set; }
        public List<string> Items { get; set; } = new();
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum CalloutVariant { Info, Guarantee, Access, Warning }

    /// <summary>The price card of a course. At most one per page.</summary>
    public class CourseOfferSection : Section
    {
        public string CourseName { get; set; } = string.Empty;
        public string CourseDescription { get; set; } = string.Empty;
        public decimal? Price { get; set; }
        public string Currency { get; set; } = "PLN";
        public decimal? RegularPrice { get; set; }

        /// <summary>Polish law asks for it next to every reduced price, so it is required with <see cref="RegularPrice"/>.</summary>
        public decimal? LowestPrice30Days { get; set; }
        public List<string> Features { get; set; } = new();
        public string? Note { get; set; }
        public Cta? Cta { get; set; }
    }

    public class InstructorSection : Section
    {
        public string? Heading { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Role { get; set; }
        public string Bio { get; set; } = string.Empty;
        public string? ImageUrl { get; set; }
        public string? ImageAlt { get; set; }
        public List<string> Highlights { get; set; } = new();
        public List<FooterLink> Links { get; set; } = new();
    }

    /// <summary>Parts and lessons. Counts and the total duration are computed by the renderers, never typed.</summary>
    public class CurriculumSection : Section
    {
        public string? Heading { get; set; }
        public string? Summary { get; set; }
        public bool ShowTotals { get; set; } = true;
        public List<CurriculumPart> Parts { get; set; } = new();
    }

    public class CurriculumPart
    {
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; }
        public List<CurriculumLesson> Lessons { get; set; } = new();
    }

    public class CurriculumLesson
    {
        public string Title { get; set; } = string.Empty;
        public int? DurationMinutes { get; set; }

        /// <summary>Shows a label only; it gives no access.</summary>
        public bool IsPreview { get; set; }
    }
}
