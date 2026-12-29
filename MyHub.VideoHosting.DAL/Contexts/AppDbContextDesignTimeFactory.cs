using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MyHub.VideoHosting.DAL.Contexts
{
    /// <summary>
    /// Design-time factory so `dotnet ef` can build migrations against the DAL by itself, without building
    /// the API host (which can't always be built locally — e.g. while it runs under a debugger that locks
    /// its output DLLs). NEVER used at runtime: the connection string is a design-time placeholder and
    /// `migrations add` does not open a connection. Runtime wiring stays in DALExtensions.AddDataAccessLayer.
    /// </summary>
    public class AppDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext(string[] args)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=localhost;Database=design_time;Username=design;Password=design")
                .Options;
            return new AppDbContext(options);
        }
    }
}
