using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>A stored inquiry, as the admin reads it.</summary>
    public record InquiryDto(Guid Id, string SectionId, DateTime CreatedUtc, IReadOnlyDictionary<string, string> Values);
}
