using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Tests.Payments;
using Hangfire;
using Hangfire.States;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>
    /// KAN-239 (RR-API-17): the account delete shared by <c>POST /account/manage/delete</c> and the Razor
    /// <c>DeletePersonalData</c> page runs the Stripe / Hangfire / refund / refresh-token cleanup before deleting the
    /// user. Stripe runs for real over the fake HTTP backend (<see cref="FakeStripeHttp"/>), hence the shared
    /// "stripe-sdk-seam" collection (process-wide Stripe statics).
    /// </summary>
    [Collection("stripe-sdk-seam")]
    public class AccountDeletionServiceTests
    {
        private const string ConnectedAccount = "acct_connected_1";

        [Fact]
        public async Task Delete_cancels_subscriptions_deletes_the_customer_and_the_hangfire_job_refunds_and_deletes_the_user()
        {
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (method == HttpMethod.Get && path == "/v1/subscriptions")
                    return (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"sub_1\",\"object\":\"subscription\",\"status\":\"active\"}]}");
                if (path.StartsWith("/v1/subscriptions/"))
                    return (HttpStatusCode.OK, "{\"id\":\"sub_1\",\"object\":\"subscription\",\"status\":\"canceled\"}");
                return (HttpStatusCode.OK, "{\"id\":\"cus_1\",\"object\":\"customer\",\"deleted\":true}");
            });
            var user = NewUser("cus_1", "job-42", subscriptionStart: DateTime.UtcNow.AddDays(10));
            var d = new Deps();

            await d.Service().DeleteAsync(user);

            var list = Assert.Single(http.Requests, r => r.Method == HttpMethod.Get && r.Path == "/v1/subscriptions");
            Assert.Contains("customer=cus_1", list.Query);
            Assert.Equal(ConnectedAccount, list.StripeAccount);
            Assert.Contains(http.Requests, r => r.Method == HttpMethod.Delete && r.Path == "/v1/subscriptions/sub_1" && r.StripeAccount == ConnectedAccount);
            Assert.Contains(http.Requests, r => r.Method == HttpMethod.Delete && r.Path == "/v1/customers/cus_1" && r.StripeAccount == ConnectedAccount);

            var hangfire = Assert.Single(d.Jobs.Calls, c => c.Method.Name == nameof(IBackgroundJobClient.ChangeState));
            Assert.Equal("job-42", hangfire.Args[0]);
            Assert.IsType<DeletedState>(hangfire.Args[1]);

            Assert.Contains(d.Checkout.Calls, c => c.Method.Name == nameof(ICheckoutService.RefundCanceledOrder) && (string?)c.Args[0] == user.Id.ToString());
            Assert.Contains(d.RefreshTokens.Calls, c => c.Method.Name == nameof(IRefreshTokenService.DeleteIssuedRefreshTokens) && (Guid)c.Args[0]! == user.Id);
            Assert.Contains(d.Users.Calls, c => c.Method.Name == nameof(IMyHubUserManager.DeleteAsync) && c.Args[0] == user);
        }

        [Fact]
        public async Task Without_a_stripe_customer_nothing_is_sent_to_stripe()
        {
            // Listing subscriptions without a Customer filter would return (and cancel) EVERY subscription of the account.
            using var http = new FakeStripeHttp((method, path, body) =>
                (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"sub_someone_else\",\"object\":\"subscription\"}]}"));
            var user = NewUser(stripeCustomerId: null!, hangfireJobId: null, subscriptionStart: DateTime.UtcNow.AddDays(-30));
            var d = new Deps();

            await d.Service().DeleteAsync(user);

            Assert.Empty(http.Requests);
            Assert.Empty(d.Jobs.Calls);
            Assert.DoesNotContain(d.Checkout.Calls, c => c.Method.Name == nameof(ICheckoutService.RefundCanceledOrder));
            Assert.Contains(d.Users.Calls, c => c.Method.Name == nameof(IMyHubUserManager.DeleteAsync));
        }

        [Fact]
        public async Task A_stripe_failure_is_logged_and_the_user_is_still_deleted()
        {
            using var http = new FakeStripeHttp((method, path, body) =>
                (HttpStatusCode.BadRequest, "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"boom\"}}"));
            var user = NewUser("cus_1", null, DateTime.UtcNow.AddDays(-30));
            var d = new Deps();

            await d.Service().DeleteAsync(user);

            Assert.NotEmpty(http.Requests);
            Assert.Contains(d.Users.Calls, c => c.Method.Name == nameof(IMyHubUserManager.DeleteAsync));
        }

        [Fact]
        public async Task A_failed_identity_delete_throws()
        {
            using var http = new FakeStripeHttp((method, path, body) => (HttpStatusCode.OK, "{}"));
            var d = new Deps();
            d.Users.Returns[nameof(IMyHubUserManager.DeleteAsync)] = Task.FromResult(IdentityResult.Failed());

            await Assert.ThrowsAsync<InvalidOperationException>(() => d.Service().DeleteAsync(NewUser(null!, null, DateTime.UtcNow)));
        }

        private static MyHubUserDto NewUser(string stripeCustomerId, string? hangfireJobId, DateTime subscriptionStart)
            => new(Guid.NewGuid(), "delete-me@test.local", "subscriber", true, stripeCustomerId, subscriptionStart,
                subscriptionStart.AddDays(30), hangfireJobId);

        private sealed class Deps
        {
            public readonly Recorder<IMyHubUserManager> Users = Recorder<IMyHubUserManager>.Create();
            public readonly Recorder<IRefreshTokenService> RefreshTokens = Recorder<IRefreshTokenService>.Create();
            public readonly Recorder<ICheckoutService> Checkout = Recorder<ICheckoutService>.Create();
            public readonly Recorder<IBackgroundJobClient> Jobs = Recorder<IBackgroundJobClient>.Create();
            public readonly Recorder<IConnectAccountsService> Connect = Recorder<IConnectAccountsService>.Create();

            public Deps()
            {
                Users.Returns[nameof(IMyHubUserManager.DeleteAsync)] = Task.FromResult(IdentityResult.Success);
                Checkout.Returns[nameof(ICheckoutService.RefundCanceledOrder)] = Task.FromResult(true);
                Jobs.Returns[nameof(IBackgroundJobClient.ChangeState)] = true;
                Connect.Returns[nameof(IConnectAccountsService.GetConnectedAccountId)] = ConnectedAccount;
            }

            public AccountDeletionService Service() => new(
                Users.Proxy, RefreshTokens.Proxy, Connect.Proxy, Checkout.Proxy, Jobs.Proxy,
                new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), NullLogger<AccountDeletionService>.Instance);
        }

        /// <summary>
        /// A recording fake for any interface: every call is recorded; the result is <see cref="Returns"/>[method name]
        /// when set, otherwise a completed task / default value.
        /// </summary>
        public class Recorder<T> : DispatchProxy where T : class
        {
            public sealed record Call(MethodInfo Method, object?[] Args);

            public List<Call> Calls { get; } = new();
            public Dictionary<string, object?> Returns { get; } = new();
            public T Proxy { get; private set; } = null!;

            public static Recorder<T> Create()
            {
                var proxy = DispatchProxy.Create<T, Recorder<T>>();
                var recorder = (Recorder<T>)(object)proxy;
                recorder.Proxy = proxy;
                return recorder;
            }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                var method = targetMethod!;
                Calls.Add(new Call(method, args ?? Array.Empty<object?>()));
                if (Returns.TryGetValue(method.Name, out var value)) return value;

                var type = method.ReturnType;
                if (type == typeof(void)) return null;
                if (type == typeof(Task)) return Task.CompletedTask;
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
                {
                    var inner = type.GetGenericArguments()[0];
                    var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
                    return fromResult.Invoke(null, new[] { inner.IsValueType ? Activator.CreateInstance(inner) : null });
                }
                return type.IsValueType ? Activator.CreateInstance(type) : null;
            }
        }
    }
}
