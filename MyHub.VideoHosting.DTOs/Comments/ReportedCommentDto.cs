using System;

namespace MyHub.VideoHosting.DTOs.Comments
{
    /// <summary>
    /// One row of the admin moderation queue: a comment that has at least one OPEN report.
    /// Admin-only surface, but still carries no email — <see cref="Author"/> is the same non-PII label
    /// the public list uses, so an admin screen can never become an address-harvesting page either.
    /// </summary>
    public record ReportedCommentDto(
        Guid CommentId,
        Guid VideoMetadataId,
        string Author,
        string Content,
        DateTimeOffset CreatedAt,
        int ReportCount,
        string? LatestReason,
        DateTimeOffset LatestReportedAt);
}
