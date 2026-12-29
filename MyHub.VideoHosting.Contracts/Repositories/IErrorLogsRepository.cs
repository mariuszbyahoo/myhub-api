using MyHub.VideoHosting.DTOs;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    public interface IErrorLogsRepository
    {
        Task<IEnumerable<ErrorLogDto>> GetErrorLogs();

        Task<ErrorLogDto> SaveNewLog(string errorLog);
    }
}
