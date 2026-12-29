using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>What a visitor sent. Everything is text: the same names come from a JSON body and from an HTML form.</summary>
    public class InquirySubmission
    {
        public string? SectionId { get; set; }
        public string? FullName { get; set; }
        public string? Company { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? Location { get; set; }
        public string? PeopleCount { get; set; }
        public string? Audience { get; set; }
        public string? CombineWith { get; set; }
        public string? Message { get; set; }

        /// <summary>"true" when the visitor ticked the consent box.</summary>
        public string? Consent { get; set; }

        /// <summary>Honeypot: hidden from people, so only a bot fills it in.</summary>
        public string? Website { get; set; }
    }

    /// <summary>One field of an internal form: its name in the contract, its configuration, its limits.</summary>
    public sealed record InquiryFieldSpec(string Name, InquiryField Config, bool Required, int MaxLength, Func<InquirySubmission, string?> Read);

    public static class InquiryRules
    {
        public const int MinPeople = 1, MaxPeople = 1000, MaxMessage = 3000;

        /// <summary>Error codes of <see cref="Validate"/>; the renderers hold the wording.</summary>
        public const string ErrorRequired = "required", ErrorTooLong = "tooLong", ErrorEmail = "email", ErrorNumber = "number", ErrorOption = "option", ErrorConsent = "consent";

        /// <summary>All fields in display order, switched on or not.</summary>
        public static IReadOnlyList<InquiryFieldSpec> Fields(InquiryFormSection s)
        {
            var f = s.Fields ?? new InquiryFields();
            return new InquiryFieldSpec[]
            {
                new("fullName", f.FullName ?? new(), true, 200, x => x.FullName),
                new("company", f.Company ?? new(), false, 200, x => x.Company),
                new("email", f.Email ?? new(), true, 254, x => x.Email),
                new("phone", f.Phone ?? new(), false, 40, x => x.Phone),
                new("location", f.Location ?? new(), false, 200, x => x.Location),
                new("peopleCount", f.PeopleCount ?? new(), false, 4, x => x.PeopleCount),
                new("audience", f.Audience ?? new(), false, 100, x => x.Audience),
                new("combineWith", f.CombineWith ?? new(), false, 100, x => x.CombineWith),
                new("message", f.Message ?? new(), false, MaxMessage, x => x.Message),
            };
        }

        public static bool IsSelect(string field) => field is "audience" or "combineWith";

        internal static void ValidateConfig(InquiryFormSection s)
        {
            SectionRules.Text("heading", s.Heading, 200);
            SectionRules.Text("intro", s.Intro, 2000);
            if (s.Mode == InquiryMode.External)
            {
                SectionRules.Required("buttonLabel", s.ButtonLabel, 80);
                if (!LinkRules.IsHttpUrl(s.ExternalUrl)) SectionRules.Fail("externalUrl " + LinkRules.HttpMessage);
                return;
            }
            // Inquiries are stored under the anchor: it outlives reordering the page, an index would not.
            if (s.AnchorId == null) SectionRules.Fail("anchorId is required for an internal form.");
            if (s.Fields?.Email?.Enabled != true) SectionRules.Fail("the email field must be enabled.");
            SectionRules.Required("consentText", s.ConsentText, 1000);
            SectionRules.Required("submitLabel", s.SubmitLabel, 60);
            SectionRules.Required("successText", s.SuccessText, 500);
            foreach (var field in Fields(s).Where(f => f.Config.Enabled))
            {
                SectionRules.Required($"fields.{field.Name}.label", field.Config.Label, 200);
                if (IsSelect(field.Name)) SectionRules.Texts($"fields.{field.Name}.options", field.Config.Options, 1, 20, 100);
            }
        }

        /// <summary>
        /// Checks a submission against the form as it is stored. Returns the values to keep (switched-on, filled-in
        /// fields only) and an error code per bad field; keep the values only when there are no errors.
        /// </summary>
        public static (Dictionary<string, string> Values, Dictionary<string, string> Errors) Validate(InquiryFormSection form, InquirySubmission sent)
        {
            var values = new Dictionary<string, string>();
            var errors = new Dictionary<string, string>();
            foreach (var field in Fields(form).Where(f => f.Config.Enabled))
            {
                var value = field.Read(sent)?.Trim();
                if (string.IsNullOrEmpty(value))
                {
                    if (field.Required) errors[field.Name] = ErrorRequired;
                    continue;
                }
                values[field.Name] = value;
                var error = field.Name switch
                {
                    "peopleCount" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= MinPeople and <= MaxPeople ? null : ErrorNumber,
                    "audience" or "combineWith" => field.Config.Options?.Contains(value) == true ? null : ErrorOption,
                    _ when value.Length > field.MaxLength => ErrorTooLong,
                    "email" => IsEmail(value) ? null : ErrorEmail,
                    _ => null,
                };
                if (error != null) errors[field.Name] = error;
            }
            if (!string.Equals(sent.Consent, "true", StringComparison.OrdinalIgnoreCase)) errors["consent"] = ErrorConsent;
            return (values, errors);
        }

        private static bool IsEmail(string value) =>
            MailAddress.TryCreate(value, out var m) && m.Address == value && m.Host.Contains('.') && !value.Any(char.IsControl);
    }
}
