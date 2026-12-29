using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// The admin users list query (<see cref="IUsersRepository.GetUsersPaginatedResult"/> and <c>GET /Users</c>) on
    /// Postgres: role filter and search in the query before paging, counts of the filtered set, roles loaded with the
    /// page, users without a role, case-insensitive search, the page-size limit.
    /// </summary>
    [Collection("app")]
    public class UsersListQueryTests
    {
        private const string Password = "Str0ng-Passw0rd!";
        private readonly AppFixture _app;
        public UsersListQueryTests(AppFixture app) => _app = app;

        private static string Tag(string name) => $"{name}{Guid.NewGuid():N}";

        private async Task<string> CreateAsync(string email, params string[] roles)
        {
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true, StripeCustomerId = "" };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            foreach (var role in roles) Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            return email;
        }

        private async Task<UsersPaginatedResultDto> PageAsync(string search, string role, int page = 1, int size = 10, UsersSort sort = UsersSort.Email)
        {
            using var scope = _app.NewScope();
            return await scope.ServiceProvider.GetRequiredService<IUsersRepository>().GetUsersPaginatedResult(search, page, size, role, sort);
        }

        private static string[] Emails(UsersPaginatedResultDto result) => result.Users.Select(u => u.UserEmail).ToArray();

        /// <summary>Three subscribers and three non-subscribers, alternating in e-mail order, under one tag.</summary>
        private async Task<(string Tag, string[] Subscribers, string[] Others)> MixedAsync()
        {
            var tag = Tag("ulmix");
            var subscribers = new List<string>();
            var others = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                var email = $"u{i}-{tag}@example.com";
                if (i % 2 == 0) subscribers.Add(await CreateAsync(email, "subscriber"));
                else others.Add(await CreateAsync(email, "nonsubscriber"));
            }
            return (tag, subscribers.ToArray(), others.ToArray());
        }

        // ---------------- positive ----------------

        [Fact]
        public async Task Role_filter_is_applied_before_paging_and_the_counts_are_of_the_filtered_set()
        {
            var (tag, subscribers, _) = await MixedAsync();

            var first = await PageAsync(tag, "subscriber", page: 1, size: 2);
            var second = await PageAsync(tag, "subscriber", page: 2, size: 2);

            Assert.Equal(subscribers.Take(2), Emails(first));
            Assert.Equal(2, first.TotalPages);
            Assert.True(first.HasMore);
            Assert.Equal(subscribers.Skip(2), Emails(second));
            Assert.False(second.HasMore);
            Assert.Equal(2, second.CurrentPage);
        }

        [Fact]
        public async Task A_page_is_read_in_two_commands_with_every_users_roles()
        {
            var tag = Tag("ulq");
            var both = await CreateAsync($"a-{tag}@example.com", "subscriber", "admin");
            for (var i = 0; i < 5; i++) await CreateAsync($"b{i}-{tag}@example.com", "nonsubscriber");

            UsersPaginatedResultDto result;
            using (var counter = new CommandCounter())
            {
                result = await PageAsync(tag, "any");
                Assert.Equal(2, counter.Count); // the count and the page with its roles; nothing per user
            }

            Assert.Equal(6, result.Users.Count());
            Assert.Equal("admin,subscriber", result.Users.Single(u => u.UserEmail == both).Role);
            Assert.All(result.Users.Where(u => u.UserEmail != both), u => Assert.Equal("nonsubscriber", u.Role));
        }

        // ---------------- negative ----------------

        [Fact]
        public async Task A_role_nobody_has_gives_an_empty_page_with_no_pages()
        {
            var (tag, _, _) = await MixedAsync();

            var result = await PageAsync(tag, "creator");

            Assert.Empty(result.Users);
            Assert.Equal(0, result.TotalPages);
            Assert.False(result.HasMore);
        }

        [Theory]
        [InlineData(101)]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task Endpoint_refuses_a_page_size_outside_one_to_a_hundred(int size)
        {
            var res = await Admin($"/Users?pageNumber=1&pageSize={size}&search=&role=any");

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // ---------------- edge ----------------

        [Theory]
        [InlineData("any", true)]
        [InlineData("Admin", false)]
        [InlineData("Subscriber", false)]
        [InlineData("NonSubscriber", false)]
        public async Task A_user_without_a_role_is_listed_under_any_and_breaks_no_filter(string role, bool listed)
        {
            var tag = Tag("ulnorole");
            var bare = await CreateAsync($"a-{tag}@example.com");
            var admin = await CreateAsync($"b-{tag}@example.com", "admin");

            var result = await PageAsync(tag, role);

            Assert.Equal(listed, Emails(result).Contains(bare));
            if (listed) Assert.Equal("", result.Users.Single(u => u.UserEmail == bare).Role);
            if (role == "Admin") Assert.Equal(new[] { admin }, Emails(result));
        }

        [Fact]
        public async Task Search_ignores_letter_case_and_counts_only_matches()
        {
            var tag = Tag("ulcase");
            var one = await CreateAsync($"Mixed.Case-{tag}@Example.com", "nonsubscriber");
            var two = await CreateAsync($"lower-{tag}@example.com", "nonsubscriber");

            var result = await PageAsync(tag.ToUpperInvariant(), "any");
            var narrower = await PageAsync($"MIXED.case-{tag}", "any");

            Assert.Equal(new[] { two, one }.OrderBy(e => e, StringComparer.Ordinal), Emails(result).OrderBy(e => e, StringComparer.Ordinal));
            Assert.Equal(new[] { one }, Emails(narrower));
            Assert.Equal(1, narrower.TotalPages);
        }

        [Fact]
        public async Task A_filtered_set_of_exactly_one_page_has_no_more_pages_and_a_page_past_the_end_is_empty()
        {
            var (tag, _, others) = await MixedAsync();

            var exact = await PageAsync(tag, "NonSubscriber", page: 1, size: 3);
            var past = await PageAsync(tag, "NonSubscriber", page: int.MaxValue, size: 100);

            Assert.Equal(others, Emails(exact));
            Assert.Equal(1, exact.TotalPages);
            Assert.False(exact.HasMore);
            Assert.Empty(past.Users);
            Assert.Equal(1, past.TotalPages);
            Assert.False(past.HasMore);
        }

        [Fact]
        public async Task Filters_and_the_registration_sort_work_together()
        {
            var (tag, subscribers, _) = await MixedAsync();

            var newestFirst = await PageAsync(tag, "subscriber", size: 100, sort: UsersSort.RegisteredNewestFirst);

            Assert.Equal(subscribers.Reverse(), Emails(newestFirst));
        }

        [Fact]
        public async Task Endpoint_accepts_the_largest_page_size_and_keeps_the_response_shape()
        {
            var tag = Tag("ulshape");
            var email = await CreateAsync($"a-{tag}@example.com", "subscriber", "admin");

            var res = await Admin($"/Users?pageNumber=1&pageSize=100&search={tag}&role=Subscriber");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.False(root.GetProperty("hasMore").GetBoolean());
            Assert.Equal(1, root.GetProperty("currentPage").GetInt32());
            Assert.Equal(1, root.GetProperty("totalPages").GetInt32());
            var user = Assert.Single(root.GetProperty("users").EnumerateArray());
            Assert.Equal(email, user.GetProperty("userEmail").GetString());
            Assert.Equal("admin,subscriber", user.GetProperty("role").GetString());
        }

        private Task<HttpResponseMessage> Admin(string path)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return _app.Client.SendAsync(req);
        }

        /// <summary>Counts the SQL commands EF executes in the creating test's async flow only.</summary>
        private sealed class CommandCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
        {
            private static readonly AsyncLocal<CommandCounter?> Active = new();
            private readonly List<IDisposable> _subscriptions = new();
            private int _count;

            public CommandCounter()
            {
                Active.Value = this;
                _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
            }

            public int Count => Volatile.Read(ref _count);

            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == DbLoggerCategory.Name) lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
            }

            public void OnNext(KeyValuePair<string, object?> e)
            {
                if (e.Key == RelationalEventId.CommandExecuting.Name && ReferenceEquals(Active.Value, this)) Interlocked.Increment(ref _count);
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }

            public void Dispose()
            {
                Active.Value = null;
                lock (_subscriptions) foreach (var s in _subscriptions) s.Dispose();
            }
        }
    }
}
