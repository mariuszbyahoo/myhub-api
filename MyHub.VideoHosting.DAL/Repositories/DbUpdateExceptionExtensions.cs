using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>
    /// Classifies <see cref="DbUpdateException"/>s so an idempotent insert can tell "the row already exists"
    /// (a unique/PK violation — the outcome the caller wanted anyway) apart from every other failure (FK
    /// violation, NOT NULL, timeout, outage…), which must surface instead of being reported as success.
    /// </summary>
    internal static class DbUpdateExceptionExtensions
    {
        /// <summary>
        /// True only when Postgres rejected the write with a unique violation (SQLSTATE 23505), which covers
        /// both UNIQUE indexes and primary keys.
        /// </summary>
        public static bool IsUniqueViolation(this DbUpdateException ex)
            => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    }
}
