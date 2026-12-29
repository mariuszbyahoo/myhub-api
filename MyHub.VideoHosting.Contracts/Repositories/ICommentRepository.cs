using MyHub.VideoHosting.DTOs.Comments;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Outcome of a report attempt — distinguishes "recorded" from "you already reported this"
    /// (idempotent, still a success to the caller) and from a missing comment.</summary>
    public enum ReportOutcome
    {
        Created,
        AlreadyReported,
        CommentNotFound
    }

    public interface ICommentRepository
    {
        /// <summary>Public read. <paramref name="requestingUserId"/> is null for anonymous callers and
        /// only drives the per-comment IsMine flag; it never filters or gates the result.</summary>
        Task<List<CommentDto>> GetByVideoAsync(Guid videoId, string? requestingUserId, CancellationToken ct);
        Task<CommentDto> AddAsync(string userId, Guid videoId, string content, CancellationToken ct);
        /// <summary>Hard-deletes the comment if the requester owns it OR is an admin. Returns false if the
        /// comment does not exist or the requester is not permitted.</summary>
        Task<bool> DeleteAsync(Guid commentId, string requestingUserId, bool isAdmin, CancellationToken ct);

        /// <summary>Records a report. Idempotent per (reporter, comment).</summary>
        Task<ReportOutcome> ReportAsync(Guid commentId, string reporterUserId, string? reason, CancellationToken ct);

        /// <summary>The admin moderation queue: comments with at least one OPEN report.</summary>
        Task<List<ReportedCommentDto>> GetReportedAsync(CancellationToken ct);

        /// <summary>Marks every open report on a comment as dismissed. False when there was nothing open.</summary>
        Task<bool> DismissReportsAsync(Guid commentId, string adminUserId, CancellationToken ct);
    }
}
