using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-228 (RR-OPS-01): e2e/seed-2fa-user.mjs writes Identity's storage formats by hand (password hash V3,
    /// authenticator key, recovery codes). This runs the real script (needs <c>node</c> on PATH) against the real
    /// schema and signs in through the account API, so a format drift fails here and not in the staging smoke.
    /// </summary>
    [Collection("app")]
    public class E2eTwoFactorSeedTests
    {
        private readonly AppFixture _app;
        public E2eTwoFactorSeedTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Seeded_account_signs_in_with_totp_and_recovery_code_and_reseeding_restores_it()
        {
            var email = $"e2e-2fa-{Guid.NewGuid():N}@test.local";
            // The quote proves the SQL escaping does not alter values (only the hash of it reaches the SQL).
            var password = $"Aa1'{Guid.NewGuid():N}";
            var secret = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567", 32);
            var code = RandomNumberGenerator.GetString("BCDFGHJKMNPQRTVWXY23456789", 10).Insert(5, "-");
            var seed = await RunSeedAsync(email, password, secret, $"{code}, AAAAA-BBBBB");
            Assert.True(seed.ExitCode == 0, seed.Error);
            await ExecuteAsync(seed.Sql);

            using (var client = await PasswordStepAsync(email, password))
            {
                var totp = await PostAsync(client, "/account/login/2fa", new { code = Totp.Compute(secret), rememberMe = false, rememberBrowser = false });
                Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
            }

            Assert.Equal(HttpStatusCode.OK, await RecoveryAsync(email, password, code));
            Assert.Equal(HttpStatusCode.Unauthorized, await RecoveryAsync(email, password, code));

            await ExecuteAsync(seed.Sql);
            Assert.Equal(HttpStatusCode.OK, await RecoveryAsync(email, password, code));
        }

        [Fact]
        public async Task Seeding_stores_the_creation_and_confirmation_time_once_and_reseeding_keeps_them()
        {
            var email = $"e2e-2fa-ts-{Guid.NewGuid():N}@test.local";
            var seed = await RunSeedAsync(email, $"Aa1{Guid.NewGuid():N}", new string('A', 32), "AAAAA-BBBBB");
            Assert.True(seed.ExitCode == 0, seed.Error);
            await ExecuteAsync(seed.Sql);
            var first = await TimestampsAsync(email);
            Assert.NotNull(first.Created);
            Assert.Equal(first.Created, first.Confirmed);

            await Task.Delay(20);
            await ExecuteAsync(seed.Sql);

            Assert.Equal(first, await TimestampsAsync(email));
        }

        private async Task<(DateTime? Created, DateTime? Confirmed)> TimestampsAsync(string email)
        {
            using var scope = _app.AccountApiServices.CreateScope();
            var normalized = email.ToUpperInvariant();
            var user = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == normalized);
            return (user.CreatedAtUtc, user.EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task Seeding_refuses_an_email_that_belongs_to_another_account()
        {
            var email = $"e2e-taken-{Guid.NewGuid():N}@test.local";
            const string original = "Original!Pass-2026";
            using (var scope = _app.AccountApiServices.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                Assert.True((await users.CreateAsync(new MyHubUser { UserName = email, Email = email, EmailConfirmed = true }, original)).Succeeded);
            }

            var seed = await RunSeedAsync(email, "Another!Pass-2026", new string('A', 32), "AAAAA-BBBBB");
            Assert.True(seed.ExitCode == 0, seed.Error);
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(seed.Sql));
            Assert.Contains("already belongs to another account", error.MessageText);

            using var check = _app.AccountApiServices.CreateScope();
            var after = check.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = (await after.FindByEmailAsync(email))!;
            Assert.True(await after.CheckPasswordAsync(user, original));
            Assert.False(user.TwoFactorEnabled);
        }

        [Fact]
        public async Task Missing_variable_fails_by_name_and_prints_no_sql()
        {
            var seed = await RunSeedAsync("a@test.local", "Some!Pass-2026", null, "AAAAA-BBBBB");
            Assert.NotEqual(0, seed.ExitCode);
            Assert.Contains("E2E_2FA_TOTP_SECRET", seed.Error);
            Assert.Empty(seed.Sql);
        }

        private async Task<HttpStatusCode> RecoveryAsync(string email, string password, string code)
        {
            using var client = await PasswordStepAsync(email, password);
            return (await PostAsync(client, "/account/login/recovery", new { recoveryCode = code })).StatusCode;
        }

        private async Task<HttpClient> PasswordStepAsync(string email, string password)
        {
            var client = _app.CreateAccountApiClient(new Uri(AppFixture.ApiUrl));
            var res = await PostAsync(client, "/account/login", new { email, password, rememberMe = false });
            Assert.Equal("{\"status\":\"two_factor_required\"}", await res.Content.ReadAsStringAsync());
            return client;
        }

        private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
            => client.SendAsync(AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) }));

        private async Task ExecuteAsync(string sql)
        {
            using var scope = _app.AccountApiServices.CreateScope();
            var connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString();
            // Own connection, unpooled: the refusal case leaves an aborted transaction behind.
            await using var connection = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        private static async Task<(int ExitCode, string Sql, string Error)> RunSeedAsync(
            string email, string password, string? secret, string codes)
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(ScriptPath());
            start.Environment["E2E_2FA_EMAIL"] = email;
            start.Environment["E2E_2FA_PASSWORD"] = password;
            start.Environment["E2E_2FA_TOTP_SECRET"] = secret ?? string.Empty;
            start.Environment["E2E_2FA_RECOVERY_CODES"] = codes;
            using var process = Process.Start(start)!;
            var sql = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, await sql, await error);
        }

        private static string ScriptPath()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "e2e", "seed-2fa-user.mjs");
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException("e2e/seed-2fa-user.mjs not found above the test output directory");
        }
    }
}
