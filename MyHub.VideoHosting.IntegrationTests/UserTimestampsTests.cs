using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// CreatedAtUtc, EmailConfirmedAtUtc and LastSignInAtUtc through the real pipeline and Postgres: the migration, the
    /// registration and confirmation endpoints, sign-in against a refresh-token exchange, accounts from before the
    /// migration, the admin users list (values and sort) and the admin exports.
    /// </summary>
    [Collection("app")]
    public class UserTimestampsTests
    {
        private const string Password = "Str0ng-Passw0rd!";
        private static readonly DateTime T1 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime T2 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime T3 = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);

        private readonly AppFixture _app;
        public UserTimestampsTests(AppFixture app) => _app = app;

        // ---------------- helpers ----------------

        private static string NewEmail(string tag) => $"{tag}-{Guid.NewGuid():N}@example.com";

        private static HttpRequestMessage SpaPost(string path, object body)
            => AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });

        private async Task<MyHubUser> StoredAsync(string email)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var normalized = email.ToUpperInvariant();
            return await db.Users.AsNoTracking().SingleAsync(u => u.NormalizedEmail == normalized);
        }

        private async Task<MyHubUser> CreateAsync(string email, bool confirmed = true)
        {
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = confirmed };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, "nonsubscriber")).Succeeded);
            return user;
        }

        /// <summary>Writes the three columns directly (an account from before the migration, or a known time), around the rules.</summary>
        private async Task SetRawAsync(string userId, DateTime? created, DateTime? confirmed, DateTime? signedIn)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"AspNetUsers\" SET \"CreatedAtUtc\" = {created}, \"EmailConfirmedAtUtc\" = {confirmed}, \"LastSignInAtUtc\" = {signedIn} WHERE \"Id\" = {userId}");
        }

        private Task<HttpResponseMessage> Admin(string path)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(req);
        }

        private async Task<HttpResponseMessage> LoginAsync(string email, string password)
        {
            using var client = _app.CreateManageApiClient();
            return await client.SendAsync(SpaPost("/account/login", new { email, password, rememberMe = false }));
        }

        private static void AssertRecent(DateTime? value, DateTime before)
        {
            Assert.NotNull(value);
            Assert.Equal(DateTimeKind.Utc, value!.Value.Kind);
            Assert.InRange(value.Value, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        }

        // ---------------- migration ----------------

        [Fact]
        public async Task Migration_adds_three_nullable_utc_columns_without_a_default()
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conn = (NpgsqlConnection)db.Database.GetDbConnection();
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT column_name, data_type, is_nullable, column_default FROM information_schema.columns " +
                "WHERE table_name = 'AspNetUsers' AND column_name IN ('CreatedAtUtc','EmailConfirmedAtUtc','LastSignInAtUtc') ORDER BY column_name", conn);
            var rows = new List<(string, string, string, object)>();
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetValue(3)));

            Assert.Equal(new[] { "CreatedAtUtc", "EmailConfirmedAtUtc", "LastSignInAtUtc" }, rows.Select(r => r.Item1));
            Assert.All(rows, r =>
            {
                Assert.Equal("timestamp with time zone", r.Item2);
                Assert.Equal("YES", r.Item3);
                Assert.Equal(DBNull.Value, r.Item4);
            });
        }

        // ---------------- registration and confirmation (1b, 1c) ----------------

        [Fact]
        public async Task Register_stores_the_creation_time_only_and_confirming_stores_the_first_confirmation_once()
        {
            var email = NewEmail("ts-register");
            var before = DateTime.UtcNow;
            using var client = _app.CreateRegistrationApiClient();

            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SpaPost("/account/register", new { email, password = Password }))).StatusCode);

            var registered = await StoredAsync(email);
            AssertRecent(registered.CreatedAtUtc, before);
            Assert.Null(registered.EmailConfirmedAtUtc);
            Assert.Null(registered.LastSignInAtUtc);

            var link = new Uri(_app.Registration.Mail.To(email).Single(m => m.Link != null).Link!);
            var query = QueryHelpers.ParseQuery(link.Query);
            var confirm = new { userId = query["userId"].ToString(), code = query["code"].ToString() };
            var beforeConfirm = DateTime.UtcNow;
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(SpaPost("/account/confirm-email", confirm))).StatusCode);

            var confirmed = await StoredAsync(email);
            AssertRecent(confirmed.EmailConfirmedAtUtc, beforeConfirm);
            Assert.Equal(registered.CreatedAtUtc, confirmed.CreatedAtUtc);

            // The same link again is 200 (idempotent) and changes neither time.
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(SpaPost("/account/confirm-email", confirm))).StatusCode);
            var again = await StoredAsync(email);
            Assert.Equal(confirmed.EmailConfirmedAtUtc, again.EmailConfirmedAtUtc);
            Assert.Equal(registered.CreatedAtUtc, again.CreatedAtUtc);
        }

        [Fact]
        public async Task An_account_from_before_the_migration_keeps_unknown_values_when_it_is_updated()
        {
            var email = NewEmail("ts-legacy");
            var user = await CreateAsync(email);
            await SetRawAsync(user.Id, null, null, null);

            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var tracked = (await users.FindByIdAsync(user.Id))!;
                tracked.DisplayName = "Renamed";
                tracked.CreatedAtUtc = T1; // refused: the creation time of an existing account never changes
                Assert.True((await users.UpdateAsync(tracked)).Succeeded);
            }

            var stored = await StoredAsync(email);
            Assert.Equal("Renamed", stored.DisplayName);
            Assert.Null(stored.CreatedAtUtc);
            Assert.Null(stored.EmailConfirmedAtUtc);
        }

        // ---------------- sign-in (1d) ----------------

        [Fact]
        public async Task Sign_in_stores_the_time_and_a_refresh_token_exchange_does_not()
        {
            var email = NewEmail("ts-signin");
            var user = await CreateAsync(email);
            var stampBefore = (await StoredAsync(email)).SecurityStamp;
            var before = DateTime.UtcNow;

            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, Password)).StatusCode);

            var signedIn = await StoredAsync(email);
            AssertRecent(signedIn.LastSignInAtUtc, before);
            Assert.Equal(stampBefore, signedIn.SecurityStamp);

            // Pin a known time, then refresh: the exchange is not a sign-in.
            await SetRawAsync(user.Id, signedIn.CreatedAtUtc, signedIn.EmailConfirmedAtUtc, T2);
            var ltrt = await SeedRefreshTokenAsync(user.Id);
            var refresh = new HttpRequestMessage(HttpMethod.Post, "/auth/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = AppFixture.ClientId }),
            };
            refresh.Headers.Add("Cookie", $"ltrt={ltrt}");
            Assert.Equal(HttpStatusCode.OK, (await _app.Client.SendAsync(refresh)).StatusCode);

            Assert.Equal(T2, (await StoredAsync(email)).LastSignInAtUtc);
        }

        [Fact]
        public async Task A_failed_sign_in_stores_nothing_and_an_older_account_gets_only_its_sign_in_time()
        {
            var email = NewEmail("ts-failed");
            var user = await CreateAsync(email);
            await SetRawAsync(user.Id, null, null, null);

            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, "Wrong-Passw0rd!")).StatusCode);
            Assert.Null((await StoredAsync(email)).LastSignInAtUtc);

            var before = DateTime.UtcNow;
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, Password)).StatusCode);

            var stored = await StoredAsync(email);
            AssertRecent(stored.LastSignInAtUtc, before);
            Assert.Null(stored.CreatedAtUtc);
            Assert.Null(stored.EmailConfirmedAtUtc);
        }

        private async Task<string> SeedRefreshTokenAsync(string userId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var clientId = Guid.Parse(AppFixture.ClientId);
            if (!await db.OAuthClients.AnyAsync(c => c.Id == clientId))
            {
                db.OAuthClients.Add(new OAuthClient
                {
                    Id = clientId, ClientSecret = "integration-secret", RedirectUri = "https://spa.test.local/sign-in-landing",
                    AllowedScopes = new List<AllowedScope> { new() { Id = Guid.NewGuid(), Scope = "openid", OAuthClientId = clientId } },
                });
            }
            var token = $"ts-ltrt-{Guid.NewGuid():N}";
            db.RefreshTokens.Add(new RefreshTokenDAO
            {
                Id = Guid.NewGuid(), Token = token, UserId = userId, CreatedAt = DateTime.UtcNow,
                Expires = DateTime.UtcNow.AddHours(8), IsRevoked = false, FamilyId = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
            return token;
        }

        // ---------------- UsersRepository.GetUsersPaginatedResult (1f) ----------------

        /// <summary>Three dated accounts and one unknown, under one search tag so the shared database does not interfere.</summary>
        private async Task<(string Tag, string Old, string Mid, string New, string Unknown)> DatedAccountsAsync()
        {
            var tag = $"tssort{Guid.NewGuid():N}";
            string Mail(string name) => $"{name}-{tag}@example.com";
            var (old, mid, @new, unknown) = (Mail("c-old"), Mail("a-mid"), Mail("d-new"), Mail("b-unknown"));
            foreach (var (email, created) in new[] { (old, (DateTime?)T1), (mid, T2), (@new, T3), (unknown, null) })
            {
                var user = await CreateAsync(email);
                await SetRawAsync(user.Id, created, created, null);
            }
            return (tag, old, mid, @new, unknown);
        }

        private async Task<List<MyHubUserDto>> PageAsync(string tag, UsersSort sort, int page = 1, int size = 10)
        {
            using var scope = _app.NewScope();
            var repo = scope.ServiceProvider.GetRequiredService<IUsersRepository>();
            return (await repo.GetUsersPaginatedResult(tag, page, size, "any", sort)).Users.ToList();
        }

        [Fact]
        public async Task GetUsersPaginatedResult_oldest_first_puts_unknown_dates_last_and_returns_the_values()
        {
            var (tag, old, mid, @new, unknown) = await DatedAccountsAsync();

            var users = await PageAsync(tag, UsersSort.RegisteredOldestFirst);

            Assert.Equal(new[] { old, mid, @new, unknown }, users.Select(u => u.UserEmail));
            Assert.Equal(T1, users[0].CreatedAtUtc);
            Assert.Equal(T1, users[0].EmailConfirmedAtUtc);
            Assert.Null(users[0].LastSignInAtUtc);
            Assert.Null(users[3].CreatedAtUtc);
        }

        [Fact]
        public async Task GetUsersPaginatedResult_refuses_an_undefined_sort()
        {
            var (tag, _, _, _, _) = await DatedAccountsAsync();

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PageAsync(tag, (UsersSort)99));
        }

        [Fact]
        public async Task GetUsersPaginatedResult_newest_first_still_puts_unknown_dates_last()
        {
            var (tag, old, mid, @new, unknown) = await DatedAccountsAsync();

            Assert.Equal(new[] { @new, mid, old, unknown }, (await PageAsync(tag, UsersSort.RegisteredNewestFirst)).Select(u => u.UserEmail));
        }

        [Fact]
        public async Task GetUsersPaginatedResult_by_email_keeps_the_previous_order_and_paging_follows_the_sort()
        {
            var (tag, old, mid, @new, unknown) = await DatedAccountsAsync();

            Assert.Equal(new[] { mid, unknown, old, @new }, (await PageAsync(tag, UsersSort.Email)).Select(u => u.UserEmail));
            Assert.Equal(new[] { @new, unknown }, (await PageAsync(tag, UsersSort.RegisteredOldestFirst, page: 2, size: 2)).Select(u => u.UserEmail));
        }

        [Fact]
        public async Task GetUsersPaginatedResult_breaks_a_tie_of_registration_times_by_email()
        {
            var tag = $"tstie{Guid.NewGuid():N}";
            var (b, a) = ($"b-{tag}@example.com", $"a-{tag}@example.com");
            foreach (var email in new[] { b, a })
                await SetRawAsync((await CreateAsync(email)).Id, T1, null, null);

            Assert.Equal(new[] { a, b }, (await PageAsync(tag, UsersSort.RegisteredNewestFirst)).Select(u => u.UserEmail));
        }

        // ---------------- GET /Users (the list as the admin screen reads it) ----------------

        [Fact]
        public async Task Users_list_endpoint_sorts_on_the_server_and_serves_the_values_as_utc()
        {
            var (tag, old, mid, @new, unknown) = await DatedAccountsAsync();

            var res = await Admin($"/Users?pageNumber=1&pageSize=10&search={tag}&role=any&sort=registered_asc");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var users = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("users").EnumerateArray().ToList();
            Assert.Equal(new[] { old, mid, @new, unknown }, users.Select(u => u.GetProperty("userEmail").GetString()));
            Assert.Equal("2026-03-01T08:00:00Z", users[0].GetProperty("createdAtUtc").GetString());
            Assert.Equal("2026-03-01T08:00:00Z", users[0].GetProperty("emailConfirmedAtUtc").GetString());
            Assert.Equal(JsonValueKind.Null, users[0].GetProperty("lastSignInAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, users[3].GetProperty("createdAtUtc").ValueKind);
        }

        [Fact]
        public async Task Users_list_endpoint_refuses_an_unknown_sort_and_a_non_admin()
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Admin("/Users?sort=newest")).StatusCode);

            var req = new HttpRequestMessage(HttpMethod.Get, "/Users?sort=registered_asc");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintToken("subscriber"));
            Assert.Equal(HttpStatusCode.Forbidden, (await _app.Client.SendAsync(req)).StatusCode);
        }

        // ---------------- UsersRepository.GetAllUsers and the exports (1g) ----------------

        [Fact]
        public async Task GetAllUsers_returns_the_values_of_every_account()
        {
            var (_, old, _, _, unknown) = await DatedAccountsAsync();
            using var scope = _app.NewScope();

            var all = await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetAllUsers();

            var dated = all.Single(u => u.UserEmail == old);
            Assert.Equal(T1, dated.CreatedAtUtc);
            Assert.Equal(T1, dated.EmailConfirmedAtUtc);
            Assert.Null(all.Single(u => u.UserEmail == unknown).CreatedAtUtc);
        }

        [Fact]
        public async Task Json_export_writes_iso_8601_utc_and_null_for_unknown()
        {
            var (_, old, _, _, unknown) = await DatedAccountsAsync();

            var res = await Admin("/Users/GetAllUsersJson");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var rows = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
            var dated = rows.Single(r => r.GetProperty("UserEmail").GetString() == old);
            Assert.Equal("2026-03-01T08:00:00.0000000Z", dated.GetProperty("CreatedAtUtc").GetString());
            Assert.Equal("2026-03-01T08:00:00.0000000Z", dated.GetProperty("EmailConfirmedAtUtc").GetString());
            Assert.Equal(JsonValueKind.Null, dated.GetProperty("LastSignInAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, rows.Single(r => r.GetProperty("UserEmail").GetString() == unknown).GetProperty("CreatedAtUtc").ValueKind);
        }

        [Fact]
        public async Task Excel_export_writes_date_time_cells_and_leaves_unknown_empty()
        {
            var (_, old, _, _, unknown) = await DatedAccountsAsync();

            var res = await Admin("/Users/GetAllUsersExcel");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var book = new XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
            var sheet = book.Worksheet("Users");
            var rows = sheet.RowsUsed().Skip(1).ToDictionary(r => r.Cell(1).GetString());
            Assert.Equal(XLDataType.DateTime, rows[old].Cell(7).DataType);
            Assert.Equal(T1, rows[old].Cell(7).GetDateTime());
            Assert.Equal(T1, rows[old].Cell(8).GetDateTime());
            Assert.True(rows[old].Cell(9).IsEmpty());
            Assert.True(rows[unknown].Cell(7).IsEmpty());
        }

        [Fact]
        public async Task Exports_refuse_a_non_admin()
        {
            foreach (var path in new[] { "/Users/GetAllUsersJson", "/Users/GetAllUsersExcel" })
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintToken("subscriber"));
                Assert.Equal(HttpStatusCode.Forbidden, (await _app.Client.SendAsync(req)).StatusCode);
            }
        }
    }
}
