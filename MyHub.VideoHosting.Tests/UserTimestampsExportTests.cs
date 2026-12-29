using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ClosedXML.Excel;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services;
using MyHub.VideoHosting.Services.IdP;
using MyHub.VideoHosting.Tests.IdP;
using Hangfire;
using Hangfire.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The three account timestamps on the admin surface: the users list (sort and values), the JSON and Excel exports,
    /// and the member's personal data export.
    /// </summary>
    public class UserTimestampsExportTests
    {
        private static readonly DateTime Created = new(2026, 7, 10, 3, 38, 24, DateTimeKind.Utc);
        private static readonly DateTime Confirmed = new(2026, 7, 10, 3, 41, 0, DateTimeKind.Utc);
        private static readonly DateTime SignedIn = new(2026, 12, 24, 16, 5, 9, DateTimeKind.Utc);

        private static MyHubUserDto User(string email, DateTime? created = null, DateTime? confirmed = null, DateTime? signedIn = null)
            => new(Guid.NewGuid(), email, "nonsubscriber", true, "", DateTime.MinValue, DateTime.MinValue, null)
            {
                CreatedAtUtc = created, EmailConfirmedAtUtc = confirmed, LastSignInAtUtc = signedIn,
            };

        // ---------------- UsersSortQuery.TryParse ----------------

        [Theory]
        [InlineData("email", UsersSort.Email)]
        [InlineData("registered_asc", UsersSort.RegisteredOldestFirst)]
        [InlineData("registered_desc", UsersSort.RegisteredNewestFirst)]
        public void TryParse_reads_each_sort_value(string value, UsersSort expected)
        {
            Assert.True(UsersSortQuery.TryParse(value, out var sort));
            Assert.Equal(expected, sort);
        }

        [Theory]
        [InlineData("registered")]
        [InlineData("1")]
        [InlineData("created_asc")]
        public void TryParse_refuses_an_unknown_value(string value)
            => Assert.False(UsersSortQuery.TryParse(value, out _));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void TryParse_of_no_value_is_the_email_order(string? value)
        {
            Assert.True(UsersSortQuery.TryParse(value, out var sort));
            Assert.Equal(UsersSort.Email, sort);
        }

        [Fact]
        public void TryParse_ignores_case_and_surrounding_blanks()
        {
            Assert.True(UsersSortQuery.TryParse("  Registered_DESC ", out var sort));
            Assert.Equal(UsersSort.RegisteredNewestFirst, sort);
        }

        // ---------------- UtcTimestamp.ToIso (no rejection path: three edge cases) ----------------

        [Fact]
        public void ToIso_writes_a_utc_value_in_iso_8601_with_a_z()
            => Assert.Equal("2026-12-24T16:05:09.0000000Z", UtcTimestamp.ToIso(SignedIn));

        [Fact]
        public void ToIso_of_an_unknown_value_is_null()
            => Assert.Null(UtcTimestamp.ToIso(null));

        [Fact]
        public void ToIso_takes_a_value_without_a_kind_as_utc()
            => Assert.Equal("2026-12-24T16:05:09.0000000Z", UtcTimestamp.ToIso(DateTime.SpecifyKind(SignedIn, DateTimeKind.Unspecified)));

        [Fact]
        public void ToIso_converts_a_local_value_to_utc()
            => Assert.Equal("2026-12-24T16:05:09.0000000Z", UtcTimestamp.ToIso(SignedIn.ToLocalTime()));

        // ---------------- UsersService.GenerateExcelFile (no rejection path: three edge cases) ----------------

        private static UsersService Service() => new(Recorder<IUsersRepository>.Create().Proxy, Recorder<IBackgroundJobClient>.Create().Proxy,
            Recorder<IMonitoringApi>.Create().Proxy, NullLogger<UsersService>.Instance);

        private static IXLWorksheet Sheet(MemoryStream stream) => new XLWorkbook(stream).Worksheet("Users");

        [Fact]
        public async Task GenerateExcelFile_writes_the_three_values_as_date_time_cells()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { User("a@example.com", Created, Confirmed, SignedIn) }));

            Assert.Equal("Registered (UTC)", sheet.Cell("G1").GetString());
            Assert.Equal("E-mail confirmed (UTC)", sheet.Cell("H1").GetString());
            Assert.Equal("Last sign-in (UTC)", sheet.Cell("I1").GetString());
            Assert.Equal(XLDataType.DateTime, sheet.Cell("G2").DataType);
            Assert.Equal(Created, sheet.Cell("G2").GetDateTime());
            Assert.Equal(XLDataType.DateTime, sheet.Cell("H2").DataType);
            Assert.Equal(Confirmed, sheet.Cell("H2").GetDateTime());
            Assert.Equal(XLDataType.DateTime, sheet.Cell("I2").DataType);
            Assert.Equal(SignedIn, sheet.Cell("I2").GetDateTime());
            Assert.Equal("yyyy-mm-dd hh:mm:ss", sheet.Cell("G2").Style.DateFormat.Format);
        }

        [Fact]
        public async Task GenerateExcelFile_leaves_an_unknown_value_empty()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { User("old@example.com") }));

            Assert.True(sheet.Cell("G2").IsEmpty());
            Assert.True(sheet.Cell("H2").IsEmpty());
            Assert.True(sheet.Cell("I2").IsEmpty());
            Assert.Equal("old@example.com", sheet.Cell("A2").GetString());
        }

        [Fact]
        public async Task GenerateExcelFile_of_no_users_writes_the_headers_only()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(Array.Empty<MyHubUserDto>()));

            Assert.Equal("Registered (UTC)", sheet.Cell("G1").GetString());
            Assert.True(sheet.Row(2).IsEmpty());
        }

        [Fact]
        public async Task GenerateExcelFile_keeps_each_users_values_on_its_own_row()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[]
            {
                User("first@example.com", Created),
                User("second@example.com", null, null, SignedIn),
            }));

            Assert.Equal(Created, sheet.Cell("G2").GetDateTime());
            Assert.True(sheet.Cell("I2").IsEmpty());
            Assert.True(sheet.Cell("G3").IsEmpty());
            Assert.Equal(SignedIn, sheet.Cell("I3").GetDateTime());
        }

        private static MyHubUserDto Subscribed(string email, DateTime start, DateTime end)
            => new(Guid.NewGuid(), email, "subscriber", true, "cus_1", start, end, null) { CreatedAtUtc = Created };

        [Fact]
        public async Task GenerateExcelFile_writes_real_invoice_dates_in_columns_d_and_e()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { Subscribed("a@example.com", Created, SignedIn) }));

            Assert.Equal(XLDataType.DateTime, sheet.Cell("D2").DataType);
            Assert.Equal(Created, sheet.Cell("D2").GetDateTime());
            Assert.Equal(SignedIn, sheet.Cell("E2").GetDateTime());
        }

        [Fact]
        public async Task GenerateExcelFile_leaves_the_never_subscribed_invoice_cells_empty()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { Subscribed("never@example.com", DateTime.MinValue, DateTime.MinValue) }));

            Assert.True(sheet.Cell("D2").IsEmpty());
            Assert.True(sheet.Cell("E2").IsEmpty());
            Assert.Equal("never@example.com", sheet.Cell("A2").GetString());
            Assert.Equal("cus_1", sheet.Cell("F2").GetString());
        }

        [Fact]
        public async Task GenerateExcelFile_empties_only_the_sentinel_end_of_the_invoice_period()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { Subscribed("a@example.com", Created, DateTime.MinValue) }));

            Assert.Equal(Created, sheet.Cell("D2").GetDateTime());
            Assert.True(sheet.Cell("E2").IsEmpty());
        }

        [Fact]
        public async Task GenerateExcelFile_empties_only_the_sentinel_start_and_keeps_rows_apart()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[]
            {
                Subscribed("a@example.com", DateTime.MinValue, SignedIn),
                Subscribed("b@example.com", Created, SignedIn),
            }));

            Assert.True(sheet.Cell("D2").IsEmpty());
            Assert.Equal(SignedIn, sheet.Cell("E2").GetDateTime());
            Assert.Equal(Created, sheet.Cell("D3").GetDateTime());
        }

        private static MyHubUserDto WithAddress(MyHubUserDto user, int? apartment = 4)
        {
            user.Address = new InvoiceAddressDto(Guid.NewGuid(), "Jan", "Kowalski", "Polna", "3A", apartment, "30-001", "Kraków", "Polska", user.Id.ToString());
            return user;
        }

        [Fact]
        public async Task GenerateExcelFile_writes_the_address_columns()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { WithAddress(User("a@example.com")) }));

            Assert.Equal(new[] { "First name", "Last name", "Street", "House no.", "Apartment no.", "Post code", "City", "Country" },
                Enumerable.Range(10, 8).Select(c => sheet.Cell(1, c).GetString()));
            Assert.Equal(new[] { "Jan", "Kowalski", "Polna", "3A", "4", "30-001", "Kraków", "Polska" },
                Enumerable.Range(10, 8).Select(c => sheet.Cell(2, c).GetFormattedString()));
        }

        [Fact]
        public async Task GenerateExcelFile_leaves_the_address_cells_of_a_user_without_one_empty()
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { User("none@example.com"), WithAddress(User("a@example.com"), apartment: null) }));

            Assert.All(Enumerable.Range(10, 8), c => Assert.True(sheet.Cell(2, c).IsEmpty(), $"column {c}"));
            Assert.Equal("Jan", sheet.Cell("J3").GetString());
            Assert.True(sheet.Cell("N3").IsEmpty());
        }

        // ---------------- UsersController.GetAll ----------------

        private readonly Recorder<IUsersService> _users = Recorder<IUsersService>.Create();

        private UsersController Controller() => new(_users.Proxy, Recorder<ICheckoutService>.Create().Proxy,
            Recorder<IWithdrawalService>.Create().Proxy, Recorder<ISettingsService>.Create().Proxy, NullLogger<UsersController>.Instance);

        private object?[] ListCall() => _users.Calls.Single(c => c.Method.Name == nameof(IUsersService.GetUsersPaginatedResult)).Args;

        [Fact]
        public async Task GetAll_passes_the_registration_sort_and_returns_the_page()
        {
            var page = new UsersPaginatedResultDto(new[] { User("a@example.com", Created) }, false, 1, 1);
            _users.Returns[nameof(IUsersService.GetUsersPaginatedResult)] = Task.FromResult(page);

            var result = await Controller().GetAll(2, 25, "a@", "subscriber", "registered_desc");

            Assert.Same(page, Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal(new object?[] { "a@", 2, 25, "subscriber", UsersSort.RegisteredNewestFirst }, ListCall());
        }

        [Fact]
        public async Task GetAll_with_an_unknown_sort_is_a_400_and_reads_nothing()
        {
            var result = await Controller().GetAll(1, 10, "", "any", "newest");

            Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Empty(_users.Calls);
        }

        [Fact]
        public async Task GetAll_without_a_sort_keeps_the_email_order()
        {
            await Controller().GetAll(1, 10, "", "any", null);

            Assert.Equal(UsersSort.Email, ListCall()[4]);
        }

        [Fact]
        public async Task GetAll_with_page_zero_is_still_a_400_before_the_sort_is_read()
        {
            var result = await Controller().GetAll(0, 10, "", "any", "nonsense");

            Assert.Equal("PageNumber and PageSize must be greater than zero.", Assert.IsType<BadRequestObjectResult>(result.Result).Value);
            Assert.Empty(_users.Calls);
        }

        [Fact]
        public async Task GetAll_with_a_page_size_over_a_hundred_is_a_400_and_reads_nothing()
        {
            var result = await Controller().GetAll(1, 101, "", "any", null);

            Assert.Equal("PageSize must be at most 100.", Assert.IsType<BadRequestObjectResult>(result.Result).Value);
            Assert.Empty(_users.Calls);
        }

        [Fact]
        public async Task GetAll_with_a_page_size_of_a_hundred_reads_the_page()
        {
            _users.Returns[nameof(IUsersService.GetUsersPaginatedResult)] = Task.FromResult(new UsersPaginatedResultDto(Array.Empty<MyHubUserDto>(), false, 1, 0));

            var result = await Controller().GetAll(1, 100, "", "any", null);

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal(100, ListCall()[2]);
        }

        // ---------------- UsersController.GetAllUsersJson (no rejection path in the action: three edge cases) ----------------

        private async Task<JsonElement> JsonExport(params MyHubUserDto[] users)
        {
            _users.Returns[nameof(IUsersService.GetAllUsers)] = Task.FromResult<IList<MyHubUserDto>>(users.ToList());
            var file = Assert.IsType<FileContentResult>(await Controller().GetAllUsersJson());
            Assert.Equal("application/json", file.ContentType);
            return JsonDocument.Parse(file.FileContents).RootElement;
        }

        [Fact]
        public async Task GetAllUsersJson_writes_the_three_values_in_iso_8601_utc()
        {
            var row = (await JsonExport(User("a@example.com", Created, Confirmed, SignedIn)))[0];

            Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("CreatedAtUtc").GetString());
            Assert.Equal("2026-07-10T03:41:00.0000000Z", row.GetProperty("EmailConfirmedAtUtc").GetString());
            Assert.Equal("2026-12-24T16:05:09.0000000Z", row.GetProperty("LastSignInAtUtc").GetString());
            Assert.Equal(DateTimeKind.Utc, DateTime.Parse(row.GetProperty("CreatedAtUtc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).Kind);
        }

        [Fact]
        public async Task GetAllUsersJson_writes_an_unknown_value_as_null()
        {
            var row = (await JsonExport(User("old@example.com")))[0];

            Assert.Equal(JsonValueKind.Null, row.GetProperty("CreatedAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("EmailConfirmedAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("LastSignInAtUtc").ValueKind);
            Assert.Equal("old@example.com", row.GetProperty("UserEmail").GetString());
        }

        [Fact]
        public async Task GetAllUsersJson_of_no_users_is_an_empty_array()
            => Assert.Equal(0, (await JsonExport()).GetArrayLength());

        [Fact]
        public async Task GetAllUsersJson_keeps_the_existing_fields()
        {
            var row = (await JsonExport(User("a@example.com", Created)))[0];

            foreach (var name in new[] { "UserEmail", "Role", "IsUserActive", "InvoicePeriodStartDateUTC", "InvoicePeriodEndDateUTC", "StripeCustomerId" })
                Assert.True(row.TryGetProperty(name, out _), name);
        }

        private static readonly string[] AddressFields = { "FirstName", "LastName", "Street", "HouseNo", "AppartmentNo", "PostCode", "City", "Country" };

        [Fact]
        public async Task GetAllUsersJson_writes_the_address_fields()
        {
            var row = (await JsonExport(WithAddress(User("a@example.com"))))[0];

            Assert.Equal(new[] { "Jan", "Kowalski", "Polna", "3A", "4", "30-001", "Kraków", "Polska" },
                AddressFields.Select(f => row.GetProperty(f).GetString()));
        }

        [Fact]
        public async Task GetAllUsersJson_writes_empty_address_fields_for_a_user_without_one()
        {
            var rows = await JsonExport(User("none@example.com"), WithAddress(User("a@example.com"), apartment: null));

            Assert.All(AddressFields, f => Assert.Equal("", rows[0].GetProperty(f).GetString()));
            Assert.Equal("", rows[1].GetProperty("AppartmentNo").GetString());
            Assert.Equal("Jan", rows[1].GetProperty("FirstName").GetString());
        }

        [Fact]
        public async Task GetAllUsersJson_writes_the_invoice_dates_in_iso_8601_utc()
        {
            var row = (await JsonExport(Subscribed("a@example.com", Created, SignedIn)))[0];

            Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("InvoicePeriodStartDateUTC").GetString());
            Assert.Equal("2026-12-24T16:05:09.0000000Z", row.GetProperty("InvoicePeriodEndDateUTC").GetString());
        }

        [Theory]
        [InlineData("th-TH")]
        [InlineData("pl-PL")]
        [InlineData("en-US")]
        public async Task GetAllUsersJson_dates_do_not_depend_on_the_server_culture(string culture)
        {
            var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
                var row = (await JsonExport(Subscribed("a@example.com", Created, SignedIn)))[0];

                Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("InvoicePeriodStartDateUTC").GetString());
                Assert.Equal("2026-12-24T16:05:09.0000000Z", row.GetProperty("InvoicePeriodEndDateUTC").GetString());
                Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("CreatedAtUtc").GetString());
            }
            finally
            {
                (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = before;
            }
        }

        [Fact]
        public async Task GetAllUsersJson_writes_the_never_subscribed_sentinel_as_null()
        {
            var row = (await JsonExport(Subscribed("never@example.com", DateTime.MinValue, DateTime.MinValue)))[0];

            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodStartDateUTC").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodEndDateUTC").ValueKind);
        }

        [Fact]
        public async Task GetAllUsersJson_nulls_only_the_sentinel_end_of_the_invoice_period()
        {
            var row = (await JsonExport(Subscribed("a@example.com", Created, DateTime.MinValue)))[0];

            Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("InvoicePeriodStartDateUTC").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodEndDateUTC").ValueKind);
        }

        [Fact]
        public async Task GetAllUsersJson_nulls_only_the_sentinel_start_of_the_invoice_period()
        {
            var row = (await JsonExport(Subscribed("a@example.com", DateTime.MinValue, SignedIn)))[0];

            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodStartDateUTC").ValueKind);
            Assert.Equal("2026-12-24T16:05:09.0000000Z", row.GetProperty("InvoicePeriodEndDateUTC").GetString());
        }

        [Fact]
        public async Task GetAllUsersJson_never_writes_the_sentinel_text_and_keeps_rows_apart()
        {
            var rows = await JsonExport(Subscribed("never@example.com", DateTime.MinValue, DateTime.MinValue), Subscribed("a@example.com", Created, SignedIn));

            Assert.DoesNotContain("0001-01-01", rows[0].GetRawText());
            Assert.Equal("2026-07-10T03:38:24.0000000Z", rows[1].GetProperty("InvoicePeriodStartDateUTC").GetString());
        }

        [Fact]
        public async Task GetAllUsersJson_converts_a_local_invoice_date_to_utc()
        {
            var row = (await JsonExport(Subscribed("a@example.com", Created.ToLocalTime(), DateTime.SpecifyKind(SignedIn, DateTimeKind.Unspecified))))[0];

            Assert.Equal("2026-07-10T03:38:24.0000000Z", row.GetProperty("InvoicePeriodStartDateUTC").GetString());
            Assert.Equal("2026-12-24T16:05:09.0000000Z", row.GetProperty("InvoicePeriodEndDateUTC").GetString());
        }

        // ---------------- both exports: SubscriptionPolicy.IsSentinel decides "never subscribed" ----------------

        public static TheoryData<DateTime> SentinelDates => new()
        {
            DateTime.MinValue,
            new DateTime(1999, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            SubscriptionPolicy.Floor.AddTicks(-1),
        };

        public static TheoryData<DateTime, string> RealDates => new()
        {
            { SubscriptionPolicy.Floor, "2000-01-01T00:00:00.0000000Z" },
            { SignedIn, "2026-12-24T16:05:09.0000000Z" },
        };

        [Theory]
        [MemberData(nameof(SentinelDates))]
        public async Task GetAllUsersJson_writes_a_date_before_2000_as_null(DateTime date)
        {
            var row = (await JsonExport(Subscribed("never@example.com", date, date)))[0];

            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodStartDateUTC").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("InvoicePeriodEndDateUTC").ValueKind);
        }

        [Theory]
        [MemberData(nameof(RealDates))]
        public async Task GetAllUsersJson_writes_a_date_from_2000_on(DateTime date, string expected)
        {
            var row = (await JsonExport(Subscribed("a@example.com", date, date)))[0];

            Assert.Equal(expected, row.GetProperty("InvoicePeriodStartDateUTC").GetString());
            Assert.Equal(expected, row.GetProperty("InvoicePeriodEndDateUTC").GetString());
        }

        [Theory]
        [MemberData(nameof(SentinelDates))]
        public async Task GenerateExcelFile_leaves_a_date_before_2000_empty(DateTime date)
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { Subscribed("never@example.com", date, date) }));

            Assert.True(sheet.Cell("D2").IsEmpty());
            Assert.True(sheet.Cell("E2").IsEmpty());
            Assert.Equal("cus_1", sheet.Cell("F2").GetString());
        }

        [Theory]
        [MemberData(nameof(RealDates))]
        public async Task GenerateExcelFile_writes_a_date_from_2000_on(DateTime date, string iso)
        {
            var sheet = Sheet(await Service().GenerateExcelFile(new[] { Subscribed("a@example.com", date, date) }));

            var expected = DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            Assert.Equal(expected, sheet.Cell("D2").GetDateTime());
            Assert.Equal(expected, sheet.Cell("E2").GetDateTime());
        }

        // ---------------- MyHubUserManager.GetPersonalDataDictionaryToDownload ----------------

        [Fact]
        public async Task PersonalData_includes_the_three_values_in_iso_8601_utc()
        {
            using var h = new IdentityServiceHarness();
            h.Clock.Set(TestClock.Start);
            var user = await h.CreateUserAsync("me@example.com");
            h.Clock.Advance(TimeSpan.FromHours(2));
            await h.SignInService().PasswordSignInAsync("me@example.com", IdentityServiceHarness.Password, false, null);
            var manager = new MyHubUserManager(h.Users);

            var data = await manager.GetPersonalDataDictionaryToDownload((await manager.FindByIdAsync(user.Id))!);

            Assert.Equal("2026-12-24T10:00:00.0000000Z", data["CreatedAtUtc"]);
            Assert.Equal("2026-12-24T10:00:00.0000000Z", data["EmailConfirmedAtUtc"]);
            Assert.Equal("2026-12-24T12:00:00.0000000Z", data["LastSignInAtUtc"]);
        }

        [Fact]
        public async Task PersonalData_of_unknown_values_says_null()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("new@example.com", confirmed: false);
            var manager = new MyHubUserManager(h.Users);

            var data = await manager.GetPersonalDataDictionaryToDownload((await manager.FindByIdAsync(user.Id))!);

            Assert.Equal("null", data["EmailConfirmedAtUtc"]);
            Assert.Equal("null", data["LastSignInAtUtc"]);
            Assert.NotEqual("null", data["CreatedAtUtc"]);
        }

        [Fact]
        public async Task PersonalData_keeps_the_existing_entries()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("me@example.com");
            var manager = new MyHubUserManager(h.Users);

            var data = await manager.GetPersonalDataDictionaryToDownload((await manager.FindByIdAsync(user.Id))!);

            Assert.Equal("me@example.com", data["Email"]);
            Assert.Equal("True", data["EmailConfirmed"]);
            Assert.Equal(user.Id, data["Id"]);
        }

        [Fact]
        public async Task PersonalData_of_an_account_that_no_longer_exists_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var manager = new MyHubUserManager(h.Users);

            await Assert.ThrowsAnyAsync<Exception>(() => manager.GetPersonalDataDictionaryToDownload(User("gone@example.com")));
        }
    }
}
