using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.PostgreSql;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// NormalizeVideoOwnerAndAddFk on a POPULATED database, on its own scratch Postgres 16 (the shared "app"
    /// fixture has already migrated to head, so it only proves the empty-database path). The schema is migrated to
    /// the migration BEFORE this one, seeded with the owner values the old upload code actually wrote (an id in the
    /// wrong case, an email, an id of no user, NULL), then migrated to head through the real IMigrator. The FK
    /// creation is the part that would abort a container start on MyHub prod if the normalization were wrong.
    /// </summary>
    public sealed class VideoOwnerMigrationTests : IAsyncLifetime
    {
        private const string PreviousMigration = "20261106202314_AddRefreshTokenFamily";
        private const string UserId = "6f7de2f1-0000-4000-8000-00000000000a";

        private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16").Build();

        public Task InitializeAsync() => _pg.StartAsync();
        public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

        private AppDbContext Context() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_pg.GetConnectionString()).Options);

        [Fact]
        public async Task Valid_owners_are_kept_in_their_stored_case_invalid_ones_are_nulled_and_the_fk_holds()
        {
            await using (var db = Context())
            {
                await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);

                await db.Database.ExecuteSqlRawAsync($@"
INSERT INTO ""AspNetUsers"" (""Id"", ""UserName"", ""NormalizedUserName"", ""Email"", ""NormalizedEmail"", ""EmailConfirmed"",
    ""PhoneNumberConfirmed"", ""TwoFactorEnabled"", ""LockoutEnabled"", ""AccessFailedCount"", ""StripeCustomerId"",
    ""SubscriptionStartDateUTC"", ""SubscriptionEndDateUTC"")
VALUES ('{UserId}', 'owner@test.local', 'OWNER@TEST.LOCAL', 'owner@test.local', 'OWNER@TEST.LOCAL', true,
    false, false, false, 0, '', now(), now());");

                await InsertFilm(db, "aaaaaaaa-0000-0000-0000-000000000001", UserId.ToUpperInvariant()); // stac-cased id
                await InsertFilm(db, "aaaaaaaa-0000-0000-0000-000000000002", "owner@test.local");          // user NAME (old cookie path)
                await InsertFilm(db, "aaaaaaaa-0000-0000-0000-000000000003", Guid.NewGuid().ToString());   // no such user
                await InsertFilm(db, "aaaaaaaa-0000-0000-0000-000000000004", null);                         // old stac path
            }

            await using (var db = Context())
            {
                await db.Database.MigrateAsync(); // to head, through NormalizeVideoOwnerAndAddFk

                Assert.Equal(UserId, await Owner(db, "aaaaaaaa-0000-0000-0000-000000000001"));
                Assert.Null(await Owner(db, "aaaaaaaa-0000-0000-0000-000000000002"));
                Assert.Null(await Owner(db, "aaaaaaaa-0000-0000-0000-000000000003"));
                Assert.Null(await Owner(db, "aaaaaaaa-0000-0000-0000-000000000004"));

                // The FK is live: an owner that is not a user is rejected…
                await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                    @"UPDATE ""VideosMetadata"" SET ""OwnerId"" = 'not-a-user' WHERE ""Id"" = 'aaaaaaaa-0000-0000-0000-000000000004'"));
                // …and deleting the owner hands the film back to admin (SET NULL), never deletes it.
                await db.Database.ExecuteSqlRawAsync($@"DELETE FROM ""AspNetUsers"" WHERE ""Id"" = '{UserId}'");
                Assert.Null(await Owner(db, "aaaaaaaa-0000-0000-0000-000000000001"));
            }
        }

        // Fixed test literals only (never user input), so inlining them keeps NULL a real SQL NULL.
        private static Task InsertFilm(AppDbContext db, string id, string? owner) =>
            db.Database.ExecuteSqlRawAsync($@"
INSERT INTO ""VideosMetadata"" (""Id"", ""Name"", ""Description"", ""Length"", ""ThumbnailName"", ""BlobUrl"", ""CreatedOn"", ""OwnerId"")
VALUES ('{id}'::uuid, 'n', 'd', '00:00:05', 't.jpg', '', now(), {(owner == null ? "NULL" : $"'{owner}'")})");

        private static async Task<string?> Owner(AppDbContext db, string id) =>
            await db.VideosMetadata.AsNoTracking().Where(v => v.Id == Guid.Parse(id)).Select(v => v.OwnerId).SingleAsync();
    }
}
