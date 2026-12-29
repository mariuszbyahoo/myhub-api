using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ClosedXML.Excel;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// <see cref="IUsersRepository.GetAllUsers"/> and the JSON and Excel exports on Postgres: users with and without an
    /// invoice address, users without a role.
    /// </summary>
    [Collection("app")]
    public class UsersExportAddressTests
    {
        private const string Password = "Str0ng-Passw0rd!";
        private readonly AppFixture _app;
        public UsersExportAddressTests(AppFixture app) => _app = app;

        private async Task<string> CreateAsync(string email, bool withAddress, params string[] roles)
        {
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true, StripeCustomerId = "" };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            foreach (var role in roles) Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            if (withAddress)
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Addresses.Add(new Address("Anna", "Nowak", "Długa", "7", 12, "00-001", "Warszawa", "Polska", user.Id));
                await db.SaveChangesAsync();
            }
            return email;
        }

        private async Task<(string With, string Without)> PairAsync()
        {
            var tag = Guid.NewGuid().ToString("N");
            return (await CreateAsync($"with-{tag}@example.com", true, "subscriber"),
                    await CreateAsync($"without-{tag}@example.com", false, "nonsubscriber"));
        }

        private Task<HttpResponseMessage> Admin(string path)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(req);
        }

        // ---------------- UsersRepository.GetAllUsers (no rejection path: three edge cases) ----------------

        [Fact]
        public async Task GetAllUsers_returns_a_users_address_and_roles()
        {
            var (with, _) = await PairAsync();
            using var scope = _app.NewScope();

            var user = (await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetAllUsers()).Single(u => u.UserEmail == with);

            Assert.NotNull(user.Address);
            Assert.Equal("Anna", user.Address!.FirstName);
            Assert.Equal("Warszawa", user.Address.City);
            Assert.Equal(12, user.Address.AppartmentNo);
            Assert.Equal("subscriber", user.Role);
        }

        [Fact]
        public async Task GetAllUsers_lists_a_user_without_an_address_next_to_one_with()
        {
            var (with, without) = await PairAsync();
            using var scope = _app.NewScope();

            var all = await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetAllUsers();

            Assert.Null(all.Single(u => u.UserEmail == without).Address);
            Assert.NotNull(all.Single(u => u.UserEmail == with).Address);
        }

        [Fact]
        public async Task GetAllUsers_lists_a_user_without_a_role()
        {
            var email = await CreateAsync($"norole-{Guid.NewGuid():N}@example.com", false);
            using var scope = _app.NewScope();

            var all = await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetAllUsers();

            Assert.Equal("", all.Single(u => u.UserEmail == email).Role);
        }

        [Fact]
        public async Task GetAllUsers_lists_every_account_once()
        {
            var (with, without) = await PairAsync();
            using var scope = _app.NewScope();

            var all = await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetAllUsers();

            Assert.Equal(all.Count, all.Select(u => u.Id).Distinct().Count());
            Assert.Single(all, u => u.UserEmail == with);
            Assert.Single(all, u => u.UserEmail == without);
        }

        // ---------------- the exports, end to end ----------------

        [Fact]
        public async Task Json_export_writes_the_address_and_empty_address_fields_for_a_user_without_one()
        {
            var (with, without) = await PairAsync();

            var res = await Admin("/Users/GetAllUsersJson");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var rows = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
            var a = rows.Single(r => r.GetProperty("UserEmail").GetString() == with);
            Assert.Equal("Anna", a.GetProperty("FirstName").GetString());
            Assert.Equal("Długa", a.GetProperty("Street").GetString());
            Assert.Equal("12", a.GetProperty("AppartmentNo").GetString());
            var b = rows.Single(r => r.GetProperty("UserEmail").GetString() == without);
            foreach (var field in new[] { "FirstName", "LastName", "Street", "HouseNo", "AppartmentNo", "PostCode", "City", "Country" })
                Assert.Equal("", b.GetProperty(field).GetString());
        }

        [Fact]
        public async Task Excel_export_writes_the_address_and_empty_cells_for_a_user_without_one()
        {
            var (with, without) = await PairAsync();

            var res = await Admin("/Users/GetAllUsersExcel");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var book = new XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
            var sheet = book.Worksheet("Users");
            Assert.Equal("First name", sheet.Cell("J1").GetString());
            var rows = sheet.RowsUsed().Skip(1).ToDictionary(r => r.Cell(1).GetString());
            Assert.Equal("Anna", rows[with].Cell(10).GetString());
            Assert.Equal("Polska", rows[with].Cell(17).GetString());
            for (var col = 10; col <= 17; col++) Assert.True(rows[without].Cell(col).IsEmpty(), $"column {col}");
        }
    }
}
