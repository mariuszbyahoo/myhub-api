using System;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    /// <summary>
    /// The cooling-off subscription dates (KAN-175 Finding 2 / KAN-185). The old switch computed
    /// now.Subtract(now.AddMonths(n)) — a NEGATIVE span — so month and year prices sent Stripe a trial_end
    /// in the past and no subscription was ever created. TrialEnd must also equal the locally granted end
    /// date: the buyer gets exactly the period paid for with the order, not one extra day.
    /// </summary>
    public class DeferredSubscriptionScheduleTests
    {
        // KAN-175's concrete input: a cooling-off checkout on 2026-11-01.
        private static readonly DateTime Checkout = new(2026, 11, 1, 15, 30, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData("day")]
        [InlineData("week")]
        [InlineData("month")]
        [InlineData("year")]
        [InlineData("MONTH")]
        [InlineData("fortnight")] // unknown -> month
        [InlineData(null)]        // missing -> month
        public void TrialFor_is_positive_for_every_interval(string? interval)
        {
            Assert.True(DeferredSubscriptionSchedule.TrialFor(interval, Checkout) > TimeSpan.Zero);
        }

        [Fact]
        public void TrialFor_matches_one_calendar_period()
        {
            var from = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(TimeSpan.FromDays(1), DeferredSubscriptionSchedule.TrialFor("day", from));
            Assert.Equal(TimeSpan.FromDays(7), DeferredSubscriptionSchedule.TrialFor("week", from));
            Assert.Equal(TimeSpan.FromDays(30), DeferredSubscriptionSchedule.TrialFor("month", from));  // Nov has 30 days
            Assert.Equal(TimeSpan.FromDays(365), DeferredSubscriptionSchedule.TrialFor("year", from));  // to 2027-11-02
            Assert.Equal(TimeSpan.FromDays(30), DeferredSubscriptionSchedule.TrialFor("unknown", from));
        }

        [Fact]
        public void Month_price_trial_ends_exactly_at_the_locally_granted_end_date()
        {
            var s = DeferredSubscriptionSchedule.For("month", Checkout, coolingOffDays: 14);

            // beginning of tomorrow = 2026-11-02; + 14 days cooling-off.
            Assert.Equal(new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc), s.StartUtc);
            // Unchanged from the previous formula: beginningOfTomorrow.AddMonths(1).AddDays(14).
            Assert.Equal(new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc), s.EndUtc);
            Assert.Equal(s.EndUtc, s.TrialEndUtc);
            // The old job sent ~2026-10-16 (in the past) for this order.
            Assert.True(s.TrialEndUtc > Checkout);
        }

        [Theory]
        [InlineData("day", 2026, 11, 17)]
        [InlineData("week", 2026, 11, 23)]
        [InlineData("year", 2027, 11, 16)]
        public void Other_intervals_grant_exactly_one_paid_period(string interval, int y, int m, int d)
        {
            var s = DeferredSubscriptionSchedule.For(interval, Checkout, coolingOffDays: 14);

            Assert.Equal(new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc), s.StartUtc);
            Assert.Equal(new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc), s.EndUtc);
            Assert.Equal(s.EndUtc, s.TrialEndUtc);
        }

        [Fact]
        public void Start_does_not_depend_on_the_interval()
        {
            // The webhook's idempotency check keys on the start before the price is resolved.
            Assert.Equal(DeferredSubscriptionSchedule.For(null, Checkout, 14).StartUtc,
                DeferredSubscriptionSchedule.For("year", Checkout, 14).StartUtc);
        }
    }
}
