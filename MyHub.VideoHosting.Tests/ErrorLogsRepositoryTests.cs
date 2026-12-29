using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-150: GetErrorLogs used Cast<ErrorLogDto>() over ClientException entities, which are unrelated
    // types, so the (now admin-only) listing threw InvalidCastException as soon as one row existed.
    public class ErrorLogsRepositoryTests
    {
        [Fact]
        public async Task GetErrorLogs_projects_stored_rows_to_dtos()
        {
            using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            ctx.ClientErrors.Add(new ClientException { Id = Guid.NewGuid(), Log = "first" });
            ctx.ClientErrors.Add(new ClientException { Id = Guid.NewGuid(), Log = "second" });
            ctx.SaveChanges();

            var logs = (await new ErrorLogsRepository(ctx).GetErrorLogs()).ToList();

            Assert.Equal(new[] { "first", "second" }, logs.Select(l => l.Log).OrderBy(l => l));
        }
    }
}
