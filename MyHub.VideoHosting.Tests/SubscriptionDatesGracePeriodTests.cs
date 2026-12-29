using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-212: pins what UsersRepository.ChangeSubscriptionDatesUTC actually stores. The +3 h on the end
    /// date is a deliberate grace period (Stripe renewal-webhook lag), not a timezone conversion — it must
    /// be exactly SubscriptionEndGracePeriod when requested, and nothing when not.
    /// </summary>
    public class SubscriptionDatesGracePeriodTests
    {
        private const string CustomerId = "cus_kan212";
        private static readonly DateTime Start = new DateTime(2026, 11, 2, 10, 15, 0, DateTimeKind.Utc);
        private static readonly DateTime End = new DateTime(2026, 12, 2, 10, 15, 0, DateTimeKind.Utc);

        private static AppDbContext NewContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var ctx = new AppDbContext(options);
            ctx.Users.Add(new MyHubUser
            {
                Id = "user-kan212",
                UserName = "user-kan212",
                Email = "user-kan212@test.local",
                StripeCustomerId = CustomerId,
                SubscriptionStartDateUTC = DateTime.MinValue,
                SubscriptionEndDateUTC = DateTime.MinValue,
            });
            ctx.SaveChanges();
            return ctx;
        }

        [Fact]
        public void Grace_period_is_three_hours()
        {
            Assert.Equal(TimeSpan.FromHours(3), UsersRepository.SubscriptionEndGracePeriod);
        }

        [Fact]
        public void Without_delay_end_date_is_stored_exactly_as_passed()
        {
            using var ctx = NewContext();
            var repo = new UsersRepository(ctx, null!);

            Assert.True(repo.ChangeSubscriptionDatesUTC(CustomerId, Start, End, false));

            var user = ctx.Users.Single(u => u.StripeCustomerId == CustomerId);
            Assert.Equal(Start, user.SubscriptionStartDateUTC);
            Assert.Equal(End, user.SubscriptionEndDateUTC);
        }

        [Fact]
        public void With_delay_end_date_is_input_plus_the_explicit_grace_period_and_start_is_untouched()
        {
            using var ctx = NewContext();
            var repo = new UsersRepository(ctx, null!);

            Assert.True(repo.ChangeSubscriptionDatesUTC(CustomerId, Start, End));

            var user = ctx.Users.Single(u => u.StripeCustomerId == CustomerId);
            Assert.Equal(Start, user.SubscriptionStartDateUTC);
            Assert.Equal(End + UsersRepository.SubscriptionEndGracePeriod, user.SubscriptionEndDateUTC);
        }

        [Fact]
        public void Unknown_customer_returns_false()
        {
            using var ctx = NewContext();
            Assert.False(new UsersRepository(ctx, null!).ChangeSubscriptionDatesUTC("cus_missing", Start, End));
        }
    }
}
