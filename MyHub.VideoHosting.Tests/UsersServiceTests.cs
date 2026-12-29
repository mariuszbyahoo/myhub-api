using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services;
using Hangfire;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    // Test backfill (batch 3): UsersService.HasUserAScheduledSubscription, AssignStripeCustomerId,
    // GetSubscriptionDates and ResetSubscriptionDates, called directly over recording fakes.
    public class UsersServiceTests
    {
        private sealed class Harness
        {
            public Recorder<IUsersRepository> Repo { get; } = Recorder<IUsersRepository>.Create();
            public Recorder<IMonitoringApi> Monitoring { get; } = Recorder<IMonitoringApi>.Create();
            public UsersService Service() => new(Repo.Proxy, Recorder<IBackgroundJobClient>.Create().Proxy, Monitoring.Proxy, NullLogger<UsersService>.Instance);

            public Harness Scheduled(params (string Id, DateTime EnqueueAt)[] jobs)
            {
                Monitoring.Returns["ScheduledJobs"] = new JobList<ScheduledJobDto>(
                    jobs.Select(j => new KeyValuePair<string, ScheduledJobDto>(j.Id, new ScheduledJobDto { EnqueueAt = j.EnqueueAt })));
                return this;
            }

            public Harness User(MyHubUserDto? user)
            {
                Repo.Returns["GetUserById"] = Task.FromResult(user!);
                return this;
            }

            public object?[]? DateChange() => Repo.Calls.SingleOrDefault(c => c.Method.Name == "ChangeSubscriptionDatesUTC")?.Args;
        }

        private static MyHubUserDto UserDto(string customerId = "cus_123")
            => new(Guid.NewGuid(), "u@example.com", "subscriber", true, customerId, DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(27), "job-1");

        // ---------------- HasUserAScheduledSubscription ----------------

        [Fact]
        public void HasUserAScheduledSubscription_is_true_for_a_job_scheduled_in_the_future()
            => Assert.True(new Harness().Scheduled(("job-1", DateTime.UtcNow.AddDays(14))).Service().HasUserAScheduledSubscription("job-1"));

        [Fact]
        public void HasUserAScheduledSubscription_is_false_for_an_unknown_job()
            => Assert.False(new Harness().Scheduled(("job-1", DateTime.UtcNow.AddDays(14))).Service().HasUserAScheduledSubscription("job-2"));

        [Fact]
        public void HasUserAScheduledSubscription_is_false_for_a_job_whose_time_has_passed()
            => Assert.False(new Harness().Scheduled(("job-1", DateTime.UtcNow.AddMinutes(-1))).Service().HasUserAScheduledSubscription("job-1"));

        [Fact]
        public void HasUserAScheduledSubscription_finds_the_job_among_others_and_reads_every_scheduled_job()
        {
            var h = new Harness().Scheduled(("a", DateTime.UtcNow.AddDays(-1)), ("job-1", DateTime.UtcNow.AddDays(1)), ("b", DateTime.UtcNow.AddDays(2)));

            Assert.True(h.Service().HasUserAScheduledSubscription("job-1"));
            Assert.Equal(new object?[] { 0, int.MaxValue }, Assert.Single(h.Monitoring.Calls).Args);
        }

        [Fact]
        public void HasUserAScheduledSubscription_with_no_scheduled_jobs_is_false()
            => Assert.False(new Harness().Scheduled().Service().HasUserAScheduledSubscription("job-1"));

        [Fact]
        public void HasUserAScheduledSubscription_matches_the_job_id_case_sensitively()
            => Assert.False(new Harness().Scheduled(("Job-1", DateTime.UtcNow.AddDays(1))).Service().HasUserAScheduledSubscription("job-1"));

        // ---------------- AssignStripeCustomerId (no rejection path) ----------------

        [Fact]
        public void AssignStripeCustomerId_passes_both_ids_to_the_repository_and_reports_success()
        {
            var h = new Harness();
            h.Repo.Returns["AssignStripeCustomerId"] = true;

            Assert.True(h.Service().AssignStripeCustomerId("user-1", "cus_123"));
            Assert.Equal(new object?[] { "user-1", "cus_123" }, Assert.Single(h.Repo.Calls).Args);
        }

        [Fact]
        public void AssignStripeCustomerId_passes_a_false_from_the_repository_through()
        {
            var h = new Harness();
            h.Repo.Returns["AssignStripeCustomerId"] = false;

            Assert.False(h.Service().AssignStripeCustomerId("unknown", "cus_123"));
        }

        [Fact]
        public void AssignStripeCustomerId_passes_an_empty_customer_id_unchanged()
        {
            var h = new Harness();

            h.Service().AssignStripeCustomerId("user-1", "");

            Assert.Equal("", Assert.Single(h.Repo.Calls).Args[1]);
        }

        [Fact]
        public void AssignStripeCustomerId_does_not_trim_the_ids()
        {
            var h = new Harness();

            h.Service().AssignStripeCustomerId(" user-1 ", " cus_1 ");

            Assert.Equal(new object?[] { " user-1 ", " cus_1 " }, Assert.Single(h.Repo.Calls).Args);
        }

        // ---------------- GetSubscriptionDates (no rejection path) ----------------

        [Fact]
        public async Task GetSubscriptionDates_returns_the_users_range()
        {
            var h = new Harness();
            var range = new SubscriptionDateRange(new DateTime(2026, 12, 1), new DateTime(2027, 1, 1));
            h.Repo.Returns["GetSubscriptionDates"] = Task.FromResult(range);

            Assert.Same(range, await h.Service().GetSubscriptionDates("user-1"));
            Assert.Equal("user-1", Assert.Single(h.Repo.Calls).Args[0]);
        }

        [Fact]
        public async Task GetSubscriptionDates_passes_a_missing_range_through_as_null()
            => Assert.Null(await new Harness().Service().GetSubscriptionDates("user-1"));

        [Fact]
        public async Task GetSubscriptionDates_passes_an_empty_user_id_to_the_repository()
        {
            var h = new Harness();

            await h.Service().GetSubscriptionDates("");

            Assert.Equal("", Assert.Single(h.Repo.Calls).Args[0]);
        }

        [Fact]
        public async Task GetSubscriptionDates_of_a_range_in_the_past_is_returned_unchanged()
        {
            var h = new Harness();
            var past = new SubscriptionDateRange(new DateTime(2020, 1, 1), new DateTime(2020, 2, 1));
            h.Repo.Returns["GetSubscriptionDates"] = Task.FromResult(past);

            Assert.Equal(new DateTime(2020, 2, 1), (await h.Service().GetSubscriptionDates("user-1")).EndDateUTC);
        }

        // ---------------- ResetSubscriptionDates ----------------

        [Fact]
        public async Task ResetSubscriptionDates_moves_both_dates_an_hour_into_the_past_without_the_delay()
        {
            var h = new Harness().User(UserDto("cus_123"));
            h.Repo.Returns["ChangeSubscriptionDatesUTC"] = true;
            var before = DateTime.UtcNow;

            Assert.True(await h.Service().ResetSubscriptionDates("user-1"));

            var args = h.DateChange()!;
            Assert.Equal("cus_123", args[0]);
            Assert.InRange((DateTime)args[1]!, before.AddHours(-1).AddSeconds(-1), DateTime.UtcNow.AddHours(-1));
            Assert.InRange((DateTime)args[2]!, before.AddHours(-1).AddSeconds(-1), DateTime.UtcNow.AddHours(-1));
            Assert.Equal(false, args[3]);
        }

        [Fact]
        public async Task ResetSubscriptionDates_for_an_unknown_user_is_false_and_changes_nothing()
        {
            var h = new Harness().User(null);

            Assert.False(await h.Service().ResetSubscriptionDates("unknown"));
            Assert.Null(h.DateChange());
        }

        [Fact]
        public async Task ResetSubscriptionDates_passes_a_failed_change_through_as_false()
        {
            var h = new Harness().User(UserDto());
            h.Repo.Returns["ChangeSubscriptionDatesUTC"] = false;

            Assert.False(await h.Service().ResetSubscriptionDates("user-1"));
        }

        [Fact]
        public async Task ResetSubscriptionDates_of_a_user_without_a_stripe_customer_still_asks_with_the_empty_id()
        {
            var h = new Harness().User(UserDto(""));

            await h.Service().ResetSubscriptionDates("user-1");

            Assert.Equal("", h.DateChange()![0]);
        }
    }
}
