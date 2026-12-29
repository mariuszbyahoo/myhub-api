using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Comments;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    public interface ICommentService
    {
        /// <summary>Public read; <paramref name="requestingUserId"/> is null for anonymous callers.</summary>
        Task<List<CommentDto>> GetByVideoAsync(Guid videoId, string? requestingUserId, CancellationToken ct);
        Task<CommentDto> AddAsync(string userId, Guid videoId, string content, CancellationToken ct);
        Task<bool> DeleteAsync(Guid commentId, string requestingUserId, bool isAdmin, CancellationToken ct);

        /// <summary>Records a report; idempotent per (reporter, comment).</summary>
        Task<ReportOutcome> ReportAsync(Guid commentId, string reporterUserId, string? reason, CancellationToken ct);

        /// <summary>Admin moderation queue: comments carrying at least one open report.</summary>
        Task<List<ReportedCommentDto>> GetReportedAsync(CancellationToken ct);

        /// <summary>Admin: dismiss every open report on a comment.</summary>
        Task<bool> DismissReportsAsync(Guid commentId, string adminUserId, CancellationToken ct);
    }
}
