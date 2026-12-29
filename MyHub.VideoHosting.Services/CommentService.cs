using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Comments;
using MyHub.VideoHosting.DTOs.Comments;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>Thin application service over <see cref="ICommentRepository"/> (matches dev's layering).</summary>
    public class CommentService : ICommentService
    {
        private readonly ICommentRepository _repo;

        public CommentService(ICommentRepository repo)
        {
            _repo = repo;
        }

        public Task<List<CommentDto>> GetByVideoAsync(Guid videoId, string? requestingUserId, CancellationToken ct)
            => _repo.GetByVideoAsync(videoId, requestingUserId, ct);

        public Task<CommentDto> AddAsync(string userId, Guid videoId, string content, CancellationToken ct)
            => _repo.AddAsync(userId, videoId, content, ct);

        public Task<bool> DeleteAsync(Guid commentId, string requestingUserId, bool isAdmin, CancellationToken ct)
            => _repo.DeleteAsync(commentId, requestingUserId, isAdmin, ct);

        public Task<ReportOutcome> ReportAsync(Guid commentId, string reporterUserId, string? reason, CancellationToken ct)
            => _repo.ReportAsync(commentId, reporterUserId, reason, ct);

        public Task<List<ReportedCommentDto>> GetReportedAsync(CancellationToken ct)
            => _repo.GetReportedAsync(ct);

        public Task<bool> DismissReportsAsync(Guid commentId, string adminUserId, CancellationToken ct)
            => _repo.DismissReportsAsync(commentId, adminUserId, ct);
    }
}
