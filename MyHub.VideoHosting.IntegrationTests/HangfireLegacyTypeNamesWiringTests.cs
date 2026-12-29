using System;
using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// The unit tests prove the resolver; this proves the booted app registers it. Jobs stored before the
    /// CreativeCookies -> MyHub rename (a cooling-off subscription is scheduled days ahead) must load on the real wiring.
    /// </summary>
    [Collection("app")]
    public class HangfireLegacyTypeNamesWiringTests
    {
        private readonly AppFixture _app;

        public HangfireLegacyTypeNamesWiringTests(AppFixture app) => _app = app;

        // AddHangfire runs its configuration lazily, on the first request for IGlobalConfiguration; ask for it
        // here so the test does not depend on which other test touched Hangfire first.
        private void BootHangfire() => _app.Services.GetRequiredService<IGlobalConfiguration>();

        [Fact]
        public void The_booted_app_loads_a_job_stored_with_the_old_type_names()
        {
            BootHangfire();
            var current = InvocationData.SerializeJob(Job.FromExpression<ICheckoutService>(c => c.CreateDeferredSubscriptionUntil("cus_1", "price_1", new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc), "pl")));
            var old = new InvocationData(current.Type.Replace("MyHub.", "CreativeCookies."), current.Method, current.ParameterTypes.Replace("MyHub.", "CreativeCookies."), current.Arguments);

            var job = old.DeserializeJob();

            Assert.Equal(typeof(ICheckoutService), job.Type);
            Assert.Equal("cus_1", job.Args[0]);
        }

        [Fact]
        public void The_booted_app_still_loads_a_job_with_the_new_names()
        {
            BootHangfire();
            var current = InvocationData.SerializeJob(Job.FromExpression<VideoDurationBackfillJob>(j => j.ExecuteAsync(default)));

            Assert.Equal(typeof(VideoDurationBackfillJob), current.DeserializeJob().Type);
        }

        [Fact]
        public void The_booted_app_does_not_invent_types_for_an_unknown_old_name()
        {
            BootHangfire();
            var unknown = new InvocationData("CreativeCookies.VideoHosting.Gone, CreativeCookies.VideoHosting.Gone, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "Run", "[]", "[]");

            Assert.ThrowsAny<Exception>(() => unknown.DeserializeJob());
        }
    }
}
