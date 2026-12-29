using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Config;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-174: the admin seed has no default password. Dev and prod run as Production and already have an
    // admin, so a missing ADMIN_PASSWORD may only fail startup on first-run seeding. Runs the real
    // UserManager/RoleManager over EF InMemory.
    public class AdminSeederTests
    {
        private const string AdminEmail = "admin@test.local";
        private const string ValidPassword = "Valid-Admin-Passw0rd";

        private static async Task<UserManager<MyHubUser>> NewUserManager()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddIdentity<MyHubUser, IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;

            await provider.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole(AdminSeeder.AdminRole));
            return provider.GetRequiredService<UserManager<MyHubUser>>();
        }

        private static async Task AddAdmin(UserManager<MyHubUser> users, string email)
        {
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(user, ValidPassword)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, AdminSeeder.AdminRole)).Succeeded);
        }

        [Fact]
        public async Task Production_with_an_existing_admin_and_no_password_starts()
        {
            var users = await NewUserManager();
            await AddAdmin(users, AdminEmail);
            var log = new ListLogger();

            await AdminSeeder.SeedAsync(users, AdminEmail, configuredPassword: null, isProduction: true, log);

            Assert.Single(await users.GetUsersInRoleAsync(AdminSeeder.AdminRole));
        }

        [Fact]
        public async Task Production_with_an_admin_under_another_email_and_no_password_starts_and_logs_information()
        {
            var users = await NewUserManager();
            await AddAdmin(users, "previous-admin@test.local");
            var log = new ListLogger();

            await AdminSeeder.SeedAsync(users, AdminEmail, configuredPassword: null, isProduction: true, log);

            Assert.Null(await users.FindByEmailAsync(AdminEmail));
            var entry = Assert.Single(log.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Contains(AdminSeeder.PasswordConfigurationKey, entry.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task Production_without_an_admin_and_without_a_password_fails_with_a_clear_message(string? password)
        {
            var users = await NewUserManager();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AdminSeeder.SeedAsync(users, AdminEmail, password, isProduction: true, new ListLogger()));

            Assert.Contains(AdminSeeder.PasswordConfigurationKey, ex.Message);
            Assert.Contains("no admin account exists", ex.Message);
            Assert.Null(await users.FindByEmailAsync(AdminEmail));
        }

        [Fact]
        public async Task Production_with_a_configured_password_creates_the_admin()
        {
            var users = await NewUserManager();

            await AdminSeeder.SeedAsync(users, AdminEmail, ValidPassword, isProduction: true, new ListLogger());

            var admin = await users.FindByEmailAsync(AdminEmail);
            Assert.NotNull(admin);
            Assert.True(admin!.EmailConfirmed);
            Assert.True(await users.IsInRoleAsync(admin, AdminSeeder.AdminRole));
            Assert.True(await users.CheckPasswordAsync(admin, ValidPassword));
        }

        [Fact]
        public async Task Non_production_without_a_password_generates_one_and_logs_only_that_it_did()
        {
            var users = await NewUserManager();
            var log = new ListLogger();

            await AdminSeeder.SeedAsync(users, AdminEmail, configuredPassword: null, isProduction: false, log);

            var admin = await users.FindByEmailAsync(AdminEmail);
            Assert.NotNull(admin);
            Assert.True(await users.IsInRoleAsync(admin!, AdminSeeder.AdminRole));
            Assert.True(await users.HasPasswordAsync(admin!));
            var entry = Assert.Single(log.Entries);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Contains("generated", entry.Message);
        }

        [Fact]
        public async Task Failed_create_is_logged_with_identity_errors_but_not_the_password_and_fails_production()
        {
            var users = await NewUserManager();
            var log = new ListLogger();
            const string weak = "alllowercaseletters"; // no digit/upper/symbol -> rejected by the default policy

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AdminSeeder.SeedAsync(users, AdminEmail, weak, isProduction: true, log));

            var error = Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("PasswordRequiresDigit", error.Message);
            Assert.DoesNotContain(weak, error.Message);
        }

        [Fact]
        public async Task Failed_create_outside_production_is_logged_and_does_not_stop_startup()
        {
            var users = await NewUserManager();
            var log = new ListLogger();

            await AdminSeeder.SeedAsync(users, AdminEmail, "alllowercaseletters", isProduction: false, log);

            Assert.Contains(log.Entries, e => e.Level == LogLevel.Error);
            Assert.Null(await users.FindByEmailAsync(AdminEmail));
        }

        private sealed class ListLogger : ILogger
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
