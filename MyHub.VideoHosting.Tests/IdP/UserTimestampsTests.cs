using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Config;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>
    /// CreatedAtUtc and EmailConfirmedAtUtc: set by <see cref="UserTimestampRules"/> on every save of
    /// <see cref="AppDbContext"/>, on every path that creates or confirms an account.
    /// </summary>
    public class UserTimestampsTests
    {
        private static readonly DateTime Now = TestClock.Start.UtcDateTime;
        private static readonly DateTime Earlier = Now.AddDays(-30);

        private static DbContextOptions<AppDbContext> NewOptions()
            => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        private static AppDbContext NewContext(DbContextOptions<AppDbContext>? options = null, TimeProvider? clock = null)
            => new(options ?? NewOptions(), clock ?? new TestClock().Set(TestClock.Start));

        private static MyHubUser NewUser(bool confirmed = false, DateTime? created = null, DateTime? confirmedAt = null)
        {
            var id = Guid.NewGuid().ToString();
            return new MyHubUser
            {
                Id = id, UserName = $"{id}@example.com", Email = $"{id}@example.com", EmailConfirmed = confirmed,
                StripeCustomerId = "", CreatedAtUtc = created, EmailConfirmedAtUtc = confirmedAt,
            };
        }

        /// <summary>A row that already exists: tracked as Unchanged with these values as its original values.</summary>
        private static MyHubUser Existing(AppDbContext ctx, bool confirmed, DateTime? created, DateTime? confirmedAt)
        {
            var user = NewUser(confirmed, created, confirmedAt);
            ctx.Attach(user);
            return user;
        }

        // ---------------- UserTimestampRules.Apply ----------------

        [Fact]
        public void Apply_stamps_the_creation_time_of_a_new_unconfirmed_account_and_no_confirmation_time()
        {
            using var ctx = NewContext();
            var user = NewUser(confirmed: false);
            ctx.Users.Add(user);

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Now, user.CreatedAtUtc);
            Assert.Null(user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_stamps_both_times_of_a_new_account_created_as_confirmed()
        {
            using var ctx = NewContext();
            var user = NewUser(confirmed: true);
            ctx.Users.Add(user);

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Now, user.CreatedAtUtc);
            Assert.Equal(Now, user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_stamps_the_first_confirmation_of_an_existing_account()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: false, created: Earlier, confirmedAt: null);
            user.EmailConfirmed = true;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Now, user.EmailConfirmedAtUtc);
            Assert.Equal(Earlier, user.CreatedAtUtc);
        }

        [Fact]
        public void Apply_refuses_a_change_of_the_creation_time()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: true, created: Earlier, confirmedAt: Earlier);
            user.CreatedAtUtc = Now;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Earlier, user.CreatedAtUtc);
            Assert.False(ctx.Entry(user).Property(u => u.CreatedAtUtc).IsModified);
        }

        [Fact]
        public void Apply_refuses_to_overwrite_the_first_confirmation_time()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: true, created: Earlier, confirmedAt: Earlier);
            user.EmailConfirmedAtUtc = Now;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Earlier, user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_refuses_a_confirmation_time_on_a_new_unconfirmed_account()
        {
            using var ctx = NewContext();
            var user = NewUser(confirmed: false, confirmedAt: Earlier);
            ctx.Users.Add(user);

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Null(user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_refuses_a_confirmation_time_written_on_an_existing_unconfirmed_account()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: false, created: Earlier, confirmedAt: null);
            user.EmailConfirmedAtUtc = Now;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Null(user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_ignores_a_creation_time_supplied_by_the_caller_of_a_new_account()
        {
            using var ctx = NewContext();
            var user = NewUser(created: Earlier);
            ctx.Users.Add(user);

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Now, user.CreatedAtUtc);
        }

        [Fact]
        public void Apply_leaves_an_unknown_creation_time_unknown_when_an_older_account_is_updated()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: true, created: null, confirmedAt: null);
            user.DisplayName = "Renamed";

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Null(user.CreatedAtUtc);
            Assert.Null(user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_keeps_the_first_confirmation_time_when_the_address_is_confirmed_again()
        {
            using var ctx = NewContext();
            // The e-mail was unconfirmed after a change of address, and is now confirmed again.
            var user = Existing(ctx, confirmed: false, created: Earlier, confirmedAt: Earlier);
            user.EmailConfirmed = true;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Earlier, user.EmailConfirmedAtUtc);
        }

        [Fact]
        public void Apply_touches_neither_a_deleted_account_nor_other_entities()
        {
            using var ctx = NewContext();
            var user = Existing(ctx, confirmed: true, created: null, confirmedAt: null);
            ctx.Users.Remove(user);
            var address = new Address { Id = Guid.NewGuid(), FirstName = "A", LastName = "B", Street = "S", HouseNo = "1", PostCode = "00-001", City = "C", Country = "PL", UserId = "x" };
            ctx.Addresses.Add(address);

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Null(user.CreatedAtUtc);
            Assert.Equal(EntityState.Deleted, ctx.Entry(user).State);
            Assert.Equal(EntityState.Added, ctx.Entry(address).State);
        }

        [Fact]
        public void Apply_sees_a_change_made_without_the_change_tracker_noticing_yet()
        {
            var options = NewOptions();
            using var ctx = NewContext(options);
            var user = Existing(ctx, confirmed: false, created: Earlier, confirmedAt: null);
            ctx.ChangeTracker.AutoDetectChangesEnabled = false;
            user.EmailConfirmed = true;

            UserTimestampRules.Apply(ctx.ChangeTracker, Now);

            Assert.Equal(Now, user.EmailConfirmedAtUtc);
        }

        // ---------------- AppDbContext.SaveChanges(bool) ----------------

        private static async Task<MyHubUser> StoredAsync(DbContextOptions<AppDbContext> options, string id)
        {
            await using var read = new AppDbContext(options);
            return await read.Users.AsNoTracking().SingleAsync(u => u.Id == id);
        }

        [Fact]
        public async Task SaveChanges_stores_the_creation_time_from_the_context_clock()
        {
            var options = NewOptions();
            var user = NewUser(confirmed: true);
            using (var ctx = NewContext(options))
            {
                ctx.Users.Add(user);
                ctx.SaveChanges(acceptAllChangesOnSuccess: true);
            }

            var stored = await StoredAsync(options, user.Id);
            Assert.Equal(Now, stored.CreatedAtUtc);
            Assert.Equal(Now, stored.EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task SaveChanges_does_not_store_a_changed_creation_time()
        {
            var options = NewOptions();
            var user = NewUser();
            using (var ctx = NewContext(options)) { ctx.Users.Add(user); ctx.SaveChanges(true); }

            using (var ctx = NewContext(options, new TestClock().Set(TestClock.Start.AddDays(1))))
            {
                var tracked = ctx.Users.Single(u => u.Id == user.Id);
                tracked.CreatedAtUtc = Now.AddYears(-1);
                ctx.SaveChanges(true);
            }

            Assert.Equal(Now, (await StoredAsync(options, user.Id)).CreatedAtUtc);
        }

        [Fact]
        public async Task SaveChanges_without_a_clock_uses_the_system_clock()
        {
            var options = NewOptions();
            var user = NewUser();
            var before = DateTime.UtcNow;
            using (var ctx = new AppDbContext(options)) { ctx.Users.Add(user); ctx.SaveChanges(true); }
            var after = DateTime.UtcNow;

            var created = (await StoredAsync(options, user.Id)).CreatedAtUtc;
            Assert.NotNull(created);
            Assert.InRange(created!.Value, before, after);
        }

        [Fact]
        public async Task SaveChanges_stores_the_first_confirmation_at_the_time_of_that_save()
        {
            var options = NewOptions();
            var user = NewUser(confirmed: false);
            using (var ctx = NewContext(options)) { ctx.Users.Add(user); ctx.SaveChanges(true); }

            var later = TestClock.Start.AddMinutes(90);
            using (var ctx = NewContext(options, new TestClock().Set(later)))
            {
                ctx.Users.Single(u => u.Id == user.Id).EmailConfirmed = true;
                ctx.SaveChanges(true);
            }

            var stored = await StoredAsync(options, user.Id);
            Assert.Equal(later.UtcDateTime, stored.EmailConfirmedAtUtc);
            Assert.Equal(Now, stored.CreatedAtUtc);
        }

        // ---------------- AppDbContext.SaveChangesAsync(bool, CancellationToken) ----------------

        [Fact]
        public async Task SaveChangesAsync_stores_the_creation_time_from_the_context_clock()
        {
            var options = NewOptions();
            var user = NewUser();
            await using (var ctx = NewContext(options))
            {
                ctx.Users.Add(user);
                await ctx.SaveChangesAsync(acceptAllChangesOnSuccess: true);
            }

            var stored = await StoredAsync(options, user.Id);
            Assert.Equal(Now, stored.CreatedAtUtc);
            Assert.Null(stored.EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task SaveChangesAsync_does_not_store_an_overwritten_confirmation_time()
        {
            var options = NewOptions();
            var user = NewUser(confirmed: true);
            await using (var ctx = NewContext(options)) { ctx.Users.Add(user); await ctx.SaveChangesAsync(true); }

            await using (var ctx = NewContext(options, new TestClock().Set(TestClock.Start.AddDays(2))))
            {
                var tracked = await ctx.Users.SingleAsync(u => u.Id == user.Id);
                tracked.EmailConfirmedAtUtc = Now.AddDays(2);
                await ctx.SaveChangesAsync(true);
            }

            Assert.Equal(Now, (await StoredAsync(options, user.Id)).EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task SaveChangesAsync_stores_the_first_confirmation_at_the_time_of_that_save()
        {
            var options = NewOptions();
            var user = NewUser(confirmed: false);
            await using (var ctx = NewContext(options)) { ctx.Users.Add(user); await ctx.SaveChangesAsync(true); }

            var later = TestClock.Start.AddHours(5);
            await using (var ctx = NewContext(options, new TestClock().Set(later)))
            {
                (await ctx.Users.SingleAsync(u => u.Id == user.Id)).EmailConfirmed = true;
                await ctx.SaveChangesAsync(true);
            }

            var stored = await StoredAsync(options, user.Id);
            Assert.Equal(later.UtcDateTime, stored.EmailConfirmedAtUtc);
            Assert.Equal(Now, stored.CreatedAtUtc);
        }

        [Fact]
        public async Task SaveChangesAsync_with_nothing_to_save_changes_nothing()
        {
            var options = NewOptions();
            await using var ctx = NewContext(options);

            Assert.Equal(0, await ctx.SaveChangesAsync(true));
            Assert.Empty(await ctx.Users.ToListAsync());
        }

        // ---------------- every path that creates or confirms an account ----------------

        [Fact]
        public async Task Registration_path_MyHubUserManager_CreateAsync_stores_the_creation_time_and_no_confirmation()
        {
            using var h = new IdentityServiceHarness();
            h.Clock.Set(TestClock.Start);
            var manager = new MyHubUserManager(h.Users);

            Assert.True((await manager.CreateAsync(new MyHubUserDto(Guid.Empty, "new@example.com", "", false, "", DateTime.MinValue, DateTime.MinValue, null), IdentityServiceHarness.Password)).Succeeded);

            var stored = await h.StoredAsync((await h.Users.FindByEmailAsync("new@example.com"))!);
            Assert.Equal(Now, stored.CreatedAtUtc);
            Assert.Null(stored.EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task Admin_seeder_path_stores_the_creation_and_confirmation_time_of_the_seeded_admin()
        {
            var clock = new TestClock().Set(TestClock.Start);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddIdentity<MyHubUser, IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
            await provider.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole(AdminSeeder.AdminRole));
            var users = provider.GetRequiredService<UserManager<MyHubUser>>();

            await AdminSeeder.SeedAsync(users, "admin@test.local", "Valid-Admin-Passw0rd", isProduction: false, NullLogger.Instance);

            var admin = await provider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Email == "admin@test.local");
            Assert.Equal(Now, admin.CreatedAtUtc);
            Assert.Equal(Now, admin.EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task Confirmation_link_path_ConfirmEmailAsync_stores_the_first_confirmation_time()
        {
            using var h = new IdentityServiceHarness();
            h.Clock.Set(TestClock.Start);
            var user = await h.CreateUserAsync("link@example.com", confirmed: false);
            var token = await h.Users.GenerateEmailConfirmationTokenAsync(user);
            h.Clock.Advance(TimeSpan.FromMinutes(7));

            Assert.True((await h.Users.ConfirmEmailAsync(user, token)).Succeeded);

            var stored = await h.StoredAsync(user);
            Assert.Equal(Now.AddMinutes(7), stored.EmailConfirmedAtUtc);
            Assert.Equal(Now, stored.CreatedAtUtc);
        }

        [Fact]
        public async Task A_second_confirmation_link_does_not_overwrite_the_first_confirmation_time()
        {
            using var h = new IdentityServiceHarness();
            h.Clock.Set(TestClock.Start);
            var user = await h.CreateUserAsync("twice@example.com", confirmed: false);
            Assert.True((await h.Users.ConfirmEmailAsync(user, await h.Users.GenerateEmailConfirmationTokenAsync(user))).Succeeded);
            h.Clock.Advance(TimeSpan.FromDays(1));

            Assert.True((await h.Users.ConfirmEmailAsync(user, await h.Users.GenerateEmailConfirmationTokenAsync(user))).Succeeded);

            Assert.Equal(Now, (await h.StoredAsync(user)).EmailConfirmedAtUtc);
        }

        [Fact]
        public async Task Confirming_a_changed_email_address_does_not_overwrite_the_first_confirmation_time()
        {
            using var h = new IdentityServiceHarness();
            h.Clock.Set(TestClock.Start);
            var user = await h.CreateUserAsync("old@example.com", confirmed: true);
            var token = await h.Users.GenerateChangeEmailTokenAsync(user, "new-address@example.com");
            h.Clock.Advance(TimeSpan.FromDays(3));

            Assert.True((await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new-address@example.com", token)).Succeeded);

            var stored = await h.StoredAsync(user);
            Assert.Equal("new-address@example.com", stored.Email);
            Assert.Equal(Now, stored.EmailConfirmedAtUtc);
            Assert.Equal(Now, stored.CreatedAtUtc);
        }

        [Fact]
        public async Task A_failed_confirmation_stores_no_confirmation_time()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("bad-link@example.com", confirmed: false);

            Assert.False((await h.Users.ConfirmEmailAsync(user, "not-a-valid-token")).Succeeded);

            var stored = await h.StoredAsync(user);
            Assert.False(stored.EmailConfirmed);
            Assert.Null(stored.EmailConfirmedAtUtc);
        }
    }
}
