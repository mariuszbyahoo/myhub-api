using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Comments;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>
    /// EF persistence for comments. Joins AspNetUsers for the author display name.
    /// TODO(UserName): the display name is currently ASP.NET Identity's UserName (≈ email in sfw-mvp);
    /// wire the dedicated UserName field here when that feature is forward-ported.
    /// </summary>
    public class CommentRepository : ICommentRepository
    {
        private readonly AppDbContext _context;

        public CommentRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<List<CommentDto>> GetByVideoAsync(Guid videoId, string? requestingUserId, CancellationToken ct)
        {
            // PUBLIC surface (anonymous readers). The raw UserName/UserId are pulled into an internal
            // row here and reduced to a non-PII label + a bool BEFORE anything is returned, so no email
            // and no user id can reach the wire. Keep the reduction between the query and the DTO —
            // never project the raw UserName straight into CommentDto.
            var rows = await _context.Comments
                .AsNoTracking()
                .Where(c => c.VideoMetadataId == videoId && !c.IsDeleted)
                .OrderByDescending(c => c.CreatedAt)
                .Join(_context.Users,
                    c => c.UserId,
                    u => u.Id,
                    (c, u) => new { c.Id, c.UserId, u.UserName, u.DisplayName, c.VideoMetadataId, c.Content, c.CreatedAt })
                .ToListAsync(ct);

            return rows
                .Select(r => new CommentDto(
                    r.Id,
                    CommentDto.ResolveAuthor(r.DisplayName, r.UserName),
                    r.VideoMetadataId,
                    r.Content,
                    r.CreatedAt,
                    // UI hint only — DeleteAsync re-checks ownership against the stored UserId.
                    !string.IsNullOrEmpty(requestingUserId)
                        && string.Equals(r.UserId, requestingUserId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        public async Task<CommentDto> AddAsync(string userId, Guid videoId, string content, CancellationToken ct)
        {
            var entity = new Comment
            {
                UserId = userId,
                VideoMetadataId = videoId,
                Content = content,
                CreatedAt = DateTimeOffset.UtcNow,
                IsDeleted = false
            };
            _context.Comments.Add(entity);
            await _context.SaveChangesAsync(ct); // Id is store-generated (gen_random_uuid) and read back here.

            var author = await _context.Users
                .Where(u => u.Id == userId)
                .Select(u => new { u.UserName, u.DisplayName })
                .FirstOrDefaultAsync(ct);

            // The creator is by definition the author → IsMine: true. Label-reduced like the list.
            return new CommentDto(
                entity.Id,
                CommentDto.ResolveAuthor(author?.DisplayName, author?.UserName),
                entity.VideoMetadataId,
                entity.Content,
                entity.CreatedAt,
                true);
        }

        public async Task<bool> DeleteAsync(Guid commentId, string requestingUserId, bool isAdmin, CancellationToken ct)
        {
            var entity = await _context.Comments.FirstOrDefaultAsync(c => c.Id == commentId, ct);
            if (entity == null) return false;
            if (!isAdmin && !string.Equals(entity.UserId, requestingUserId, StringComparison.OrdinalIgnoreCase))
                return false;

            // Hard delete (matches dev's final behavior; the cascade FK would also remove any future child rows).
            _context.Comments.Remove(entity);
            await _context.SaveChangesAsync(ct);
            return true;
        }

        // ── reporting / moderation queue ──────────────────────────────────────────────────────────

        public async Task<ReportOutcome> ReportAsync(Guid commentId, string reporterUserId, string? reason, CancellationToken ct)
        {
            if (!await _context.Comments.AnyAsync(c => c.Id == commentId && !c.IsDeleted, ct))
                return ReportOutcome.CommentNotFound;

            // Idempotent per (reporter, comment): a repeat report is a no-op, not a duplicate row and not
            // an error. The unique index is the backstop if two requests race.
            if (await _context.CommentReports.AnyAsync(r => r.CommentId == commentId && r.ReporterUserId == reporterUserId, ct))
                return ReportOutcome.AlreadyReported;

            var report = new CommentReport
            {
                CommentId = commentId,
                ReporterUserId = reporterUserId,
                Reason = reason,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _context.CommentReports.Add(report);

            try
            {
                await _context.SaveChangesAsync(ct);
                return ReportOutcome.Created;
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Lost the race against a concurrent identical report — the unique index held, which is
                // exactly the intended outcome. Report it as already-reported rather than a 500. Detach the
                // rejected row so a later SaveChanges on this scoped context does not retry it.
                // ONLY the unique violation means "already reported": any other DbUpdateException (FK
                // violation because the comment was deleted meanwhile, outage…) propagates — nothing was
                // stored, so it must not be reported as success.
                _context.Entry(report).State = EntityState.Detached;
                return ReportOutcome.AlreadyReported;
            }
        }

        public async Task<List<ReportedCommentDto>> GetReportedAsync(CancellationToken ct)
        {
            // Only OPEN reports (DismissedAt == null) surface in the queue. Grouped per comment so the
            // admin sees one row with a distinct-reporter count, not one row per report.
            var open = await _context.CommentReports
                .AsNoTracking()
                .Where(r => r.DismissedAt == null)
                .GroupBy(r => r.CommentId)
                .Select(g => new
                {
                    CommentId = g.Key,
                    ReportCount = g.Count(),
                    LatestReportedAt = g.Max(x => x.CreatedAt)
                })
                .ToListAsync(ct);

            if (open.Count == 0) return new List<ReportedCommentDto>();

            var ids = open.Select(o => o.CommentId).ToList();

            var comments = await _context.Comments
                .AsNoTracking()
                .Where(c => ids.Contains(c.Id) && !c.IsDeleted)
                .Join(_context.Users, c => c.UserId, u => u.Id,
                    (c, u) => new { c.Id, c.VideoMetadataId, c.Content, c.CreatedAt, u.UserName, u.DisplayName })
                .ToListAsync(ct);

            // Latest reason per comment, fetched separately so the grouping above stays translatable.
            var reasons = await _context.CommentReports
                .AsNoTracking()
                .Where(r => ids.Contains(r.CommentId) && r.DismissedAt == null)
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new { r.CommentId, r.Reason, r.CreatedAt })
                .ToListAsync(ct);

            var latestReason = reasons
                .GroupBy(r => r.CommentId)
                .ToDictionary(g => g.Key, g => g.First().Reason);

            var countByComment = open.ToDictionary(o => o.CommentId);

            return comments
                .Select(c => new ReportedCommentDto(
                    c.Id,
                    c.VideoMetadataId,
                    CommentDto.ResolveAuthor(c.DisplayName, c.UserName), // same non-PII rule as the public list
                    c.Content,
                    c.CreatedAt,
                    countByComment[c.Id].ReportCount,
                    latestReason.TryGetValue(c.Id, out var reason) ? reason : null,
                    countByComment[c.Id].LatestReportedAt))
                .OrderByDescending(r => r.ReportCount)
                .ThenByDescending(r => r.LatestReportedAt)
                .ToList();
        }

        public async Task<bool> DismissReportsAsync(Guid commentId, string adminUserId, CancellationToken ct)
        {
            var open = await _context.CommentReports
                .Where(r => r.CommentId == commentId && r.DismissedAt == null)
                .ToListAsync(ct);
            if (open.Count == 0) return false;

            var now = DateTimeOffset.UtcNow;
            foreach (var r in open)
            {
                // Recorded, not deleted: the row stays as evidence and the unique index keeps the same
                // reporter from simply re-raising it.
                r.DismissedAt = now;
                r.DismissedByUserId = adminUserId;
            }
            await _context.SaveChangesAsync(ct);
            return true;
        }
    }
}
