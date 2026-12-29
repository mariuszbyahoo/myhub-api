using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.DTOs.Localization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-189 on a REAL PostgreSQL: AnnouncementRepository.Dismiss and CommentRepository.ReportAsync treat a
    /// lost insert race as "already done" ONLY when Postgres reports a unique violation (23505). Any other
    /// DbUpdateException — here an FK violation (23503) because the parent row vanished between the
    /// repository's existence check and its INSERT — must surface instead of being reported as success.
    ///
    /// <para>
    /// Both repositories check-then-insert, so the race window is between their pre-checks and SaveChanges.
    /// The tests open that window deterministically: the repository runs on its own DbContext carrying a
    /// <see cref="BeforeSaveInterceptor"/> that, right before the INSERT, commits a conflicting change from a
    /// separate DI scope (the "other request").
    /// </para>
    /// </summary>
    [Collection("app")]
    public class IdempotentInsertErrorClassificationTests
    {
        private readonly AppFixture _app;

        public IdempotentInsertErrorClassificationTests(AppFixture app) => _app = app;

        // ── AnnouncementRepository.Dismiss ────────────────────────────────────────────────────────

        [Fact]
        public async Task Dismiss_losing_the_race_to_a_concurrent_identical_dismiss_is_success()
        {
            var announcementId = await SeedAnnouncementAsync();
            const string userId = "kan189-dismiss-dup";

            using var ctx = NewInterceptedContext(() => InOtherScopeAsync(db =>
            {
                db.AnnouncementDismissals.Add(new AnnouncementDismissal
                {
                    AnnouncementId = announcementId, UserId = userId, DismissedAtUtc = DateTime.UtcNow
                });
                return Task.CompletedTask;
            }));

            var result = await new AnnouncementRepository(ctx).Dismiss(announcementId, userId, DateTime.UtcNow);

            Assert.True(result);
            Assert.Equal(1, await CountAsync(db => db.AnnouncementDismissals
                .CountAsync(d => d.AnnouncementId == announcementId && d.UserId == userId)));
            Assert.Empty(ctx.ChangeTracker.Entries()); // the rejected entry is not left behind to be retried
        }

        [Fact]
        public async Task Dismiss_failing_for_any_other_db_reason_surfaces_instead_of_reporting_success()
        {
            var announcementId = await SeedAnnouncementAsync();
            const string userId = "kan189-dismiss-fk";

            // The announcement is deleted after Dismiss checked it exists → the INSERT hits the FK (23503).
            using var ctx = NewInterceptedContext(() => InOtherScopeAsync(async db =>
                await db.Announcements.Where(a => a.Id == announcementId).ExecuteDeleteAsync()));

            var ex = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                new AnnouncementRepository(ctx).Dismiss(announcementId, userId, DateTime.UtcNow));

            var pg = Assert.IsType<PostgresException>(ex.InnerException);
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, pg.SqlState);
            Assert.Equal(0, await CountAsync(db => db.AnnouncementDismissals.CountAsync(d => d.AnnouncementId == announcementId)));
        }

        // ── CommentRepository.ReportAsync ─────────────────────────────────────────────────────────

        [Fact]
        public async Task Report_losing_the_race_to_a_concurrent_identical_report_is_already_reported()
        {
            var (commentId, reporterId) = await SeedCommentAndReporterAsync();

            using var ctx = NewInterceptedContext(() => InOtherScopeAsync(db =>
            {
                db.CommentReports.Add(new CommentReport
                {
                    CommentId = commentId, ReporterUserId = reporterId, CreatedAt = DateTimeOffset.UtcNow
                });
                return Task.CompletedTask;
            }));

            var result = await new CommentRepository(ctx).ReportAsync(commentId, reporterId, "spam", CancellationToken.None);

            Assert.Equal(ReportOutcome.AlreadyReported, result);
            Assert.Equal(1, await CountAsync(db => db.CommentReports
                .CountAsync(r => r.CommentId == commentId && r.ReporterUserId == reporterId)));
            Assert.Empty(ctx.ChangeTracker.Entries()); // the rejected entry is not left behind to be retried
        }

        [Fact]
        public async Task Report_failing_for_any_other_db_reason_surfaces_instead_of_already_reported()
        {
            var (commentId, reporterId) = await SeedCommentAndReporterAsync();

            // The comment is deleted after ReportAsync checked it exists → the INSERT hits the FK (23503).
            using var ctx = NewInterceptedContext(() => InOtherScopeAsync(async db =>
                await db.Comments.Where(c => c.Id == commentId).ExecuteDeleteAsync()));

            var ex = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                new CommentRepository(ctx).ReportAsync(commentId, reporterId, "spam", CancellationToken.None));

            var pg = Assert.IsType<PostgresException>(ex.InnerException);
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, pg.SqlState);
            Assert.Equal(0, await CountAsync(db => db.CommentReports.CountAsync(r => r.CommentId == commentId)));
        }

        // ── helpers ───────────────────────────────────────────────────────────────────────────────

        private AppDbContext NewInterceptedContext(Func<Task> beforeFirstSave)
        {
            string connectionString;
            using (var scope = _app.NewScope())
                connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()!;

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connectionString)
                .AddInterceptors(new BeforeSaveInterceptor(beforeFirstSave))
                .Options;
            return new AppDbContext(options);
        }

        private async Task InOtherScopeAsync(Func<AppDbContext, Task> work)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await work(db);
            await db.SaveChangesAsync();
        }

        private async Task<int> CountAsync(Func<AppDbContext, Task<int>> query)
        {
            using var scope = _app.NewScope();
            return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        private async Task<Guid> SeedAnnouncementAsync()
        {
            var id = Guid.NewGuid();
            await InOtherScopeAsync(db =>
            {
                db.Announcements.Add(new Announcement
                {
                    Id = id,
                    Title = LocalizedText.For("en", "KAN-189"),
                    BodyMarkdown = LocalizedText.For("en", "body"),
                    PublishFromUtc = DateTime.UtcNow.AddMinutes(-1),
                    CreatedAtUtc = DateTime.UtcNow
                });
                return Task.CompletedTask;
            });
            return id;
        }

        private async Task<(Guid CommentId, string ReporterId)> SeedCommentAndReporterAsync()
        {
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var author = new MyHubUser { UserName = $"kan189-author-{Guid.NewGuid():N}@test.local" };
            author.Email = author.UserName;
            var reporter = new MyHubUser { UserName = $"kan189-reporter-{Guid.NewGuid():N}@test.local" };
            reporter.Email = reporter.UserName;
            Assert.True((await users.CreateAsync(author, "Viewer!2026")).Succeeded);
            Assert.True((await users.CreateAsync(reporter, "Viewer!2026")).Succeeded);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var videoId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = videoId, JobId = jobId, Name = "kan189", Description = "", Length = "", ThumbnailName = "",
                BlobUrl = "", HlsMasterPlaylistPath = $"videos/{jobId}/master.m3u8",
                IsPublic = true, CreatedOn = DateTimeOffset.UtcNow,
            });
            var comment = new Comment
            {
                UserId = author.Id, VideoMetadataId = videoId, Content = "reported", CreatedAt = DateTimeOffset.UtcNow
            };
            db.Comments.Add(comment);
            await db.SaveChangesAsync();
            return (comment.Id, reporter.Id);
        }

        /// <summary>Runs a hook once, immediately before the context's first SaveChanges hits the database.</summary>
        private sealed class BeforeSaveInterceptor : SaveChangesInterceptor
        {
            private Func<Task>? _hook;

            public BeforeSaveInterceptor(Func<Task> hook) => _hook = hook;

            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var hook = Interlocked.Exchange(ref _hook, null);
                if (hook != null) await hook();
                return result;
            }
        }
    }
}
