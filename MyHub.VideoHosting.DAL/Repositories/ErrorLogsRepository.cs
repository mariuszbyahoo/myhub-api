using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class ErrorLogsRepository : IErrorLogsRepository
    {
        private AppDbContext _ctx;
        public ErrorLogsRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        public async Task<IEnumerable<ErrorLogDto>> GetErrorLogs()
        {
            var res = await _ctx.ClientErrors.ToListAsync();
            // Project, don't Cast: ClientException does not derive from ErrorLogDto, so Cast threw
            // InvalidCastException on the first row.
            return res.Select(e => new ErrorLogDto(e.Log)).ToList();
        }

        public async Task<ErrorLogDto> SaveNewLog(string errorLog)
        {
            var newError = new ClientException() { Id = Guid.NewGuid(), Log = errorLog };

            var res = await _ctx.AddAsync(newError);
            _ctx.SaveChanges();
            if (res == null) return null;
            else
            {
                return new ErrorLogDto(res.Entity.Log);
            }
        }
    }
}
