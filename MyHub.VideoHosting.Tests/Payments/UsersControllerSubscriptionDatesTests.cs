using System;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MyHub.VideoHosting.Contracts.Payments;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // GET /Users/SubscriptionDates: the dates of the caller named by the validated stac, never of anyone else.
    public class UsersControllerSubscriptionDatesTests
    {
        private readonly Recorder<IUsersService> _users = Recorder<IUsersService>.Create();

        private UsersController Controller(params Claim[] claims) => new(_users.Proxy, Recorder<ICheckoutService>.Create().Proxy,
            Recorder<IWithdrawalService>.Create().Proxy, Recorder<ISettingsService>.Create().Proxy, NullLogger<UsersController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")) },
            },
        };

        [Fact]
        public async Task SubscriptionDates_returns_the_callers_range()
        {
            var range = new SubscriptionDateRange(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            _users.Returns[nameof(IUsersService.GetSubscriptionDates)] = Task.FromResult(range);

            var result = await Controller(new Claim(ClaimTypes.NameIdentifier, "user-1")).SubscriptionDates();

            Assert.Same(range, result.Value);
            Assert.Equal("user-1", Assert.Single(_users.Calls).Args[0]);
        }

        [Fact]
        public async Task SubscriptionDates_without_a_user_id_returns_null_and_reads_nothing()
        {
            var result = await Controller(new Claim(ClaimTypes.Email, "a@b.c")).SubscriptionDates();

            Assert.Null(result?.Value); // no range for an unidentified caller
            Assert.Empty(_users.Calls);
        }

        [Fact]
        public async Task SubscriptionDates_for_a_user_without_dates_passes_the_null_through()
        {
            var result = await Controller(new Claim(ClaimTypes.NameIdentifier, "user-1")).SubscriptionDates();

            Assert.Null(result.Value);
            Assert.Single(_users.Calls);
        }

        [Fact]
        public async Task SubscriptionDates_with_an_empty_user_id_reads_nothing()
        {
            await Controller(new Claim(ClaimTypes.NameIdentifier, "")).SubscriptionDates();

            Assert.Empty(_users.Calls);
        }
    }
}
