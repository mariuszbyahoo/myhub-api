using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// An inquiry form. Internal: MyHub shows the form, stores the inquiry and mails the owner. External: a heading and
    /// one button to somebody else's form; nothing is stored or sent.
    /// </summary>
    public class InquiryFormSection : Section
    {
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public InquiryMode Mode { get; set; }
        public string? Heading { get; set; }
        public string? Intro { get; set; }

        // Internal.
        public InquiryFields Fields { get; set; } = new();
        public string? ConsentText { get; set; }
        public string? SubmitLabel { get; set; }
        public string? SuccessText { get; set; }

        // External.
        public string? ExternalUrl { get; set; }
        public string? ButtonLabel { get; set; }
    }

    public enum InquiryMode { Internal, External }

    /// <summary>The fields a form may show. Full name (when shown) and email are required from the visitor.</summary>
    public class InquiryFields
    {
        public InquiryField FullName { get; set; } = new();
        public InquiryField Company { get; set; } = new();
        public InquiryField Email { get; set; } = new();
        public InquiryField Phone { get; set; } = new();
        public InquiryField Location { get; set; } = new();
        public InquiryField PeopleCount { get; set; } = new();
        public InquiryField Audience { get; set; } = new();
        public InquiryField CombineWith { get; set; } = new();
        public InquiryField Message { get; set; } = new();
    }

    public class InquiryField
    {
        public bool Enabled { get; set; }
        public string? Label { get; set; }

        /// <summary>Choices; used by <see cref="InquiryFields.Audience"/> and <see cref="InquiryFields.CombineWith"/>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Options { get; set; }
    }
}
