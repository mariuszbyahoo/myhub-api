using System;
using System.Linq.Expressions;
using System.Threading;
using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.DAL.Config;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Jobs stored before the CreativeCookies -> MyHub rename carry assembly-qualified type names with the old
    /// prefix (Hangfire.Core 1.8.5 stores Type and ParameterTypes that way). The stored data below is built with
    /// Hangfire's own serializer and then rewritten to the old names, so its shape is what an old build wrote.
    /// </summary>
    public class HangfireLegacyTypeNamesTests
    {
        private static InvocationData Stored(Job job) => InvocationData.SerializeJob(job);

        /// <summary>The same row an old build wrote: every "MyHub." in the type names back to "CreativeCookies.".</summary>
        private static InvocationData AsOldBuildWroteIt(InvocationData current) => new(
            current.Type.Replace("MyHub.", "CreativeCookies."),
            current.Method,
            current.ParameterTypes.Replace("MyHub.", "CreativeCookies."),
            current.Arguments);

        /// <summary>Loads the job with the resolver registered through the production extension; the global setting is restored.</summary>
        private static Job Resolved(InvocationData data) => WithResolver(() => GlobalConfiguration.Configuration.UseLegacyTypeNames(), data.DeserializeJob);

        // Hangfire keeps the resolver in a process-wide static, so every test that sets it restores it.
        private static T WithResolver<T>(Action configure, Func<T> act)
        {
            var before = TypeHelper.CurrentTypeResolver;
            try { configure(); return act(); }
            finally { TypeHelper.CurrentTypeResolver = before; }
        }

        private static InvocationData OldData(Expression<Action<ICheckoutService>> call) =>
            AsOldBuildWroteIt(Stored(Job.FromExpression(call)));

        // ---- positive: the three stored job kinds resolve to the new types ----

        [Fact]
        public void Old_cooling_off_job_resolves_to_the_new_ICheckoutService()
        {
            var trialEnd = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var old = OldData(c => c.CreateDeferredSubscriptionUntil("cus_1", "price_1", trialEnd, "pl"));
            Assert.StartsWith("CreativeCookies.VideoHosting.Contracts.Infrastructure.Stripe.ICheckoutService, CreativeCookies.VideoHosting.Contracts", old.Type);

            var job = Resolved(old);

            Assert.Equal(typeof(ICheckoutService), job.Type);
            Assert.Equal(nameof(ICheckoutService.CreateDeferredSubscriptionUntil), job.Method.Name);
            Assert.Equal(4, job.Method.GetParameters().Length);
            Assert.Equal(new object?[] { "cus_1", "price_1", trialEnd, "pl" }, job.Args);
        }

        [Fact]
        public void Old_video_processing_job_resolves_to_the_new_VideoProcessingJob()
        {
            var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
            var old = AsOldBuildWroteIt(Stored(Job.FromExpression<VideoProcessingJob>(j => j.ExecuteAsync(id, CancellationToken.None, null))));
            Assert.StartsWith("CreativeCookies.VideoHosting.API.BackgroundJobs.VideoProcessingJob, CreativeCookies.VideoHosting.API", old.Type);

            var job = Resolved(old);

            Assert.Equal(typeof(VideoProcessingJob), job.Type);
            Assert.Equal(nameof(VideoProcessingJob.ExecuteAsync), job.Method.Name);
            Assert.Equal(id, job.Args[0]);
        }

        [Fact]
        public void Old_duration_backfill_job_resolves_to_the_new_VideoDurationBackfillJob()
        {
            var old = AsOldBuildWroteIt(Stored(Job.FromExpression<VideoDurationBackfillJob>(j => j.ExecuteAsync(CancellationToken.None))));
            Assert.StartsWith("CreativeCookies.VideoHosting.API.BackgroundJobs.VideoDurationBackfillJob, CreativeCookies.VideoHosting.API", old.Type);

            var job = Resolved(old);

            Assert.Equal(typeof(VideoDurationBackfillJob), job.Type);
            Assert.Equal(nameof(VideoDurationBackfillJob.ExecuteAsync), job.Method.Name);
        }

        /// <summary>The recurring job, with the exact Type string read from the dev database before the rename.</summary>
        [Fact]
        public void Recurring_reconciliation_job_stored_on_dev_resolves()
        {
            var stored = new InvocationData(
                "CreativeCookies.VideoHosting.Infrastructure.Stripe.StripeEventReconciliationJob, CreativeCookies.VideoHosting.Infrastructure, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "RunAsync",
                "[\"System.Threading.CancellationToken, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e\"]",
                "[null]");

            var job = Resolved(stored);

            Assert.Equal(typeof(StripeEventReconciliationJob), job.Type);
            Assert.Equal("RunAsync", job.Method.Name);
        }

        // ---- negative ----

        [Fact]
        public void Without_the_resolver_the_old_name_does_not_load()
        {
            var old = OldData(c => c.CreateDeferredSubscriptionUntil("cus_1", "price_1", DateTime.UtcNow, "pl"));

            Assert.ThrowsAny<Exception>(() => WithResolver(() => GlobalConfiguration.Configuration.UseDefaultTypeResolver(), old.DeserializeJob));
        }

        [Fact]
        public void An_unknown_type_with_the_old_prefix_still_fails_to_load()
        {
            var unknown = new InvocationData(
                "CreativeCookies.VideoHosting.Nothing.Like.This, CreativeCookies.VideoHosting.Nothing, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "Run", "[]", "[]");

            Assert.ThrowsAny<Exception>(() => Resolved(unknown));
            Assert.ThrowsAny<Exception>(() => HangfireLegacyTypeNames.Resolve(unknown.Type));
        }

        [Fact]
        public void A_method_that_no_longer_exists_on_a_resolved_type_fails_to_load()
        {
            var old = new InvocationData(
                "CreativeCookies.VideoHosting.API.BackgroundJobs.VideoDurationBackfillJob, CreativeCookies.VideoHosting.API, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "NoSuchMethod", "[]", "[]");

            Assert.ThrowsAny<Exception>(() => Resolved(old));
        }

        // ---- edge ----

        [Fact]
        public void A_job_written_by_the_new_build_resolves_unchanged()
        {
            var current = Stored(Job.FromExpression<VideoDurationBackfillJob>(j => j.ExecuteAsync(CancellationToken.None)));
            Assert.StartsWith("MyHub.VideoHosting.API.BackgroundJobs.VideoDurationBackfillJob", current.Type);

            Assert.Equal(typeof(VideoDurationBackfillJob), Resolved(current).Type);
        }

        [Fact]
        public void The_three_argument_overload_scheduled_by_an_older_build_still_resolves()
        {
            var trialEnd = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var job = Resolved(OldData(c => c.CreateDeferredSubscriptionUntil("cus_1", "price_1", trialEnd)));

            Assert.Equal(3, job.Method.GetParameters().Length);
            Assert.Equal(typeof(ICheckoutService), job.Type);
        }

        [Theory]
        [InlineData("System.String, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e")]
        [InlineData("Hangfire.Server.PerformContext, Hangfire.Core, Version=1.8.0.0, Culture=neutral, PublicKeyToken=null")]
        [InlineData("")]
        public void Names_without_the_old_prefix_are_not_touched(string name)
        {
            Assert.Equal(name, HangfireLegacyTypeNames.Map(name));
        }

        [Fact]
        public void Map_rewrites_type_assembly_and_generic_arguments_but_not_lookalikes()
        {
            Assert.Equal(
                "System.Collections.Generic.List`1[[MyHub.VideoHosting.DTOs.Films.FilmTileDto, MyHub.VideoHosting.DTOs, Version=1.0.0.0]], System.Private.CoreLib",
                HangfireLegacyTypeNames.Map("System.Collections.Generic.List`1[[CreativeCookies.VideoHosting.DTOs.Films.FilmTileDto, CreativeCookies.VideoHosting.DTOs, Version=1.0.0.0]], System.Private.CoreLib"));
            // Only a name that starts with the token is ours; a namespace that merely contains it is not.
            Assert.Equal("Other.CreativeCookies.Thing, Other.CreativeCookies", HangfireLegacyTypeNames.Map("Other.CreativeCookies.Thing, Other.CreativeCookies"));
        }

        [Fact]
        public void Map_passes_null_through()
        {
            Assert.Null(HangfireLegacyTypeNames.Map(null!));
        }

        [Fact]
        public void UseLegacyTypeNames_registers_the_resolver_with_Hangfire()
        {
            var before = TypeHelper.CurrentTypeResolver;
            try
            {
                GlobalConfiguration.Configuration.UseLegacyTypeNames();

                Assert.Equal(
                    typeof(VideoProcessingJob),
                    TypeHelper.CurrentTypeResolver("CreativeCookies.VideoHosting.API.BackgroundJobs.VideoProcessingJob, CreativeCookies.VideoHosting.API, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"));
            }
            finally
            {
                TypeHelper.CurrentTypeResolver = before;
            }
        }
    }
}
