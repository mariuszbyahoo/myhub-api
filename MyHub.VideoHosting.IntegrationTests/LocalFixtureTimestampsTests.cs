using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// e2e/local-fixture.sql creates two accounts by plain SQL, around the application. It is run here inside a
    /// transaction that is always rolled back, so the shared test database keeps none of its rows.
    /// </summary>
    [Collection("app")]
    public class LocalFixtureTimestampsTests
    {
        private static readonly string[] FixtureUsers = { "a1b2c3d4-0000-0000-0000-000000000001", "a1b2c3d4-0000-0000-0000-000000000002" };
        private static readonly DateTime Pinned = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        private readonly AppFixture _app;
        public LocalFixtureTimestampsTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Fixture_accounts_get_a_creation_and_confirmation_time_and_reapplying_keeps_them()
        {
            await using var connection = await OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            try
            {
                // The fixture copies the password hash of the account the local API seeds (named in the fixture);
                // here a test account under another address stands in for it.
                var fixture = await FixtureSqlAsync();
                await ExecAsync(connection, tx, $"""
                    INSERT INTO "AspNetUsers" ("Id","StripeCustomerId","SubscriptionStartDateUTC","SubscriptionEndDateUTC",
                      "UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PasswordHash",
                      "SecurityStamp","ConcurrencyStamp","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount")
                    VALUES (gen_random_uuid()::text, '', now(), now(), '{SourceEmail}', '{SourceEmail.ToUpperInvariant()}',
                      '{SourceEmail}', '{SourceEmail.ToUpperInvariant()}', true, 'not-a-real-hash',
                      gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0)
                    """);
                await ExecAsync(connection, tx, fixture);
                var first = await TimestampsAsync(connection, tx);
                Assert.Equal(2, first.Count);
                Assert.All(first, row => { Assert.NotNull(row.Created); Assert.Equal(row.Created, row.Confirmed); });

                // now() is constant inside one transaction: pin a different time, so a re-apply that rewrote it would show.
                await ExecAsync(connection, tx, $"UPDATE \"AspNetUsers\" SET \"CreatedAtUtc\" = '{Pinned:O}', \"EmailConfirmedAtUtc\" = '{Pinned:O}' WHERE \"Id\" IN ('{FixtureUsers[0]}','{FixtureUsers[1]}')");
                await ExecAsync(connection, tx, fixture);

                Assert.All(await TimestampsAsync(connection, tx), row => { Assert.Equal(Pinned, row.Created); Assert.Equal(Pinned, row.Confirmed); });
            }
            finally
            {
                await tx.RollbackAsync();
            }
        }

        private async Task<NpgsqlConnection> OpenAsync()
        {
            using var scope = _app.NewScope();
            var cs = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString();
            var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs) { Pooling = false }.ConnectionString);
            await connection.OpenAsync();
            return connection;
        }

        private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, tx);
            await command.ExecuteNonQueryAsync();
        }

        private static async Task<List<(string Id, DateTime? Created, DateTime? Confirmed)>> TimestampsAsync(NpgsqlConnection connection, NpgsqlTransaction tx)
        {
            await using var command = new NpgsqlCommand(
                "SELECT \"Id\", \"CreatedAtUtc\", \"EmailConfirmedAtUtc\" FROM \"AspNetUsers\" WHERE \"Id\" = ANY(@ids) ORDER BY \"Id\"", connection, tx);
            command.Parameters.AddWithValue("ids", FixtureUsers);
            var rows = new List<(string, DateTime?, DateTime?)>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetDateTime(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2)));
            return rows;
        }

        private const string SourceEmail = "fixture-source@test.local";

        /// <summary>The fixture as committed, with its source account's address replaced by the test one.</summary>
        private static async Task<string> FixtureSqlAsync()
        {
            var sql = await File.ReadAllTextAsync(FixturePath());
            var source = System.Text.RegularExpressions.Regex.Match(sql, "WHERE \"Email\" = '([^']+)'").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(source));
            return sql.Replace($"'{source}'", $"'{SourceEmail}'");
        }

        private static string FixturePath()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "e2e", "local-fixture.sql");
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException("e2e/local-fixture.sql not found above the test output directory");
        }
    }
}
