using System;
using System.Collections.Generic;
using System.Linq;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-11 (design §2.2): the /account ProblemDetails helpers, called directly. The generic-code table is in
    // AccountApiTests.Framework_problems_get_a_generic_code.
    public class AccountProblemsTests
    {
        private static HttpContext Http(string path = "/account/login", bool withMvc = true)
        {
            var services = new ServiceCollection().AddLogging();
            if (withMvc) services.AddMvcCore();
            var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            ctx.Request.Path = path;
            return ctx;
        }

        private static ProblemDetailsContext ProblemContext(string path, ProblemDetails problem, int responseStatus = 200)
        {
            var http = Http(path);
            http.Response.StatusCode = responseStatus;
            return new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem };
        }

        // ---------------- IsAccountPath ----------------

        [Fact]
        public void IsAccountPath_is_true_under_account() => Assert.True(AccountProblems.IsAccountPath(Http("/account/login").Request));

        [Theory]
        [InlineData("/accounts/login")]
        [InlineData("/auth/token")]
        [InlineData("/api/account")]
        public void IsAccountPath_is_false_for_other_paths_even_with_the_same_prefix(string path)
            => Assert.False(AccountProblems.IsAccountPath(Http(path).Request));

        [Fact]
        public void IsAccountPath_is_true_for_the_bare_prefix() => Assert.True(AccountProblems.IsAccountPath(Http("/account").Request));

        [Fact]
        public void IsAccountPath_ignores_case() => Assert.True(AccountProblems.IsAccountPath(Http("/ACCOUNT/Manage").Request));

        [Fact]
        public void IsAccountPath_is_false_for_the_root() => Assert.False(AccountProblems.IsAccountPath(Http("/").Request));

        // ---------------- Customize ----------------

        [Fact]
        public void Customize_gives_an_account_problem_without_a_code_the_generic_one()
        {
            var ctx = ProblemContext("/account/manage/profile", new ProblemDetails { Status = 404 });

            AccountProblems.Customize(ctx);

            Assert.Equal(AccountErrorCodes.NotFound, ctx.ProblemDetails.Extensions[AccountProblems.CodeKey]);
        }

        [Fact]
        public void Customize_without_a_problem_status_uses_the_response_status()
        {
            var ctx = ProblemContext("/account/login", new ProblemDetails { Status = null }, responseStatus: 415);

            AccountProblems.Customize(ctx);

            Assert.Equal(AccountErrorCodes.UnsupportedMediaType, ctx.ProblemDetails.Extensions[AccountProblems.CodeKey]);
        }

        [Fact]
        public void Customize_counts_an_errors_extension_as_validation_errors()
        {
            var problem = new ProblemDetails { Status = 400 };
            problem.Extensions[AccountProblems.ErrorsKey] = new Dictionary<string, string[]> { ["email"] = new[] { "x" } };
            var ctx = ProblemContext("/account/register", problem);

            AccountProblems.Customize(ctx);

            Assert.Equal(AccountErrorCodes.ValidationFailed, problem.Extensions[AccountProblems.CodeKey]);
        }

        [Fact]
        public void Customize_treats_an_empty_validation_problem_as_a_plain_bad_request()
        {
            var ctx = ProblemContext("/account/register", new HttpValidationProblemDetails { Status = 400 });

            AccountProblems.Customize(ctx);

            Assert.Equal(AccountErrorCodes.BadRequest, ctx.ProblemDetails.Extensions[AccountProblems.CodeKey]);
        }

        // ---------------- DefaultCodeFor ----------------

        [Fact]
        public void DefaultCodeFor_ignores_the_validation_flag_outside_400()
            => Assert.Equal(AccountErrorCodes.Unauthorized, AccountProblems.DefaultCodeFor(401, hasValidationErrors: true));

        [Theory]
        [InlineData(418)]
        [InlineData(499)]
        public void DefaultCodeFor_an_unmapped_client_status_is_bad_request(int status)
            => Assert.Equal(AccountErrorCodes.BadRequest, AccountProblems.DefaultCodeFor(status, false));

        // ---------------- Create ----------------

        [Fact]
        public void Create_builds_the_problem_with_status_title_and_code()
        {
            var problem = AccountProblems.Create(Http(), 403, AccountErrorCodes.CsrfFailed, "Nope.");

            Assert.Equal(403, problem.Status);
            Assert.Equal("Nope.", problem.Title);
            Assert.Equal(AccountErrorCodes.CsrfFailed, problem.Extensions[AccountProblems.CodeKey]);
            Assert.False(problem.Extensions.ContainsKey(AccountProblems.ErrorsKey));
        }

        [Fact]
        public void Create_without_the_problem_details_factory_fails_loudly()
            => Assert.Throws<InvalidOperationException>(() => AccountProblems.Create(Http(withMvc: false), 400, AccountErrorCodes.BadRequest));

        [Fact]
        public void Create_with_an_empty_errors_map_adds_no_errors_key()
        {
            var problem = AccountProblems.Create(Http(), 400, AccountErrorCodes.ValidationFailed, errors: new Dictionary<string, string[]>());

            Assert.False(problem.Extensions.ContainsKey(AccountProblems.ErrorsKey));
        }

        [Fact]
        public void Create_without_a_title_takes_the_frameworks_default_title_and_type()
        {
            var problem = AccountProblems.Create(Http(), 404, AccountErrorCodes.NotFound);

            Assert.False(string.IsNullOrEmpty(problem.Title));
            Assert.False(string.IsNullOrEmpty(problem.Type));
        }

        // ---------------- Result ----------------

        [Fact]
        public void Result_is_a_problem_json_object_result_with_the_status()
        {
            var result = AccountProblems.Result(Http(), 401, AccountErrorCodes.Unauthorized, "Sign in.");

            Assert.Equal(401, result.StatusCode);
            Assert.Equal(new[] { AccountProblems.ContentType }, result.ContentTypes.ToArray());
            Assert.Equal(AccountErrorCodes.Unauthorized, Assert.IsAssignableFrom<ProblemDetails>(result.Value).Extensions[AccountProblems.CodeKey]);
        }

        [Fact]
        public void Result_without_the_problem_details_factory_fails_loudly()
            => Assert.Throws<InvalidOperationException>(() => AccountProblems.Result(Http(withMvc: false), 401, AccountErrorCodes.Unauthorized));

        [Fact]
        public void Result_carries_the_errors_map()
        {
            var errors = new Dictionary<string, string[]> { ["email"] = new[] { "disposable_email" } };

            var result = AccountProblems.Result(Http(), 400, AccountErrorCodes.DisposableEmail, errors: errors);

            Assert.Same(errors, Assert.IsAssignableFrom<ProblemDetails>(result.Value).Extensions[AccountProblems.ErrorsKey]);
        }

        [Fact]
        public void Result_for_a_server_error_keeps_500_on_result_and_body()
        {
            var result = AccountProblems.Result(Http(), 500, AccountErrorCodes.ServerError);

            Assert.Equal(500, result.StatusCode);
            Assert.Equal(500, Assert.IsAssignableFrom<ProblemDetails>(result.Value).Status);
        }

        // ---------------- PasswordPolicyFailed ----------------

        [Fact]
        public void PasswordPolicyFailed_is_400_validation_failed_with_the_codes_under_password()
        {
            var result = AccountProblems.PasswordPolicyFailed(Http(), new[] { new IdentityError { Code = "PasswordTooShort" } });

            Assert.Equal(400, result.StatusCode);
            var problem = Assert.IsAssignableFrom<ProblemDetails>(result.Value);
            Assert.Equal(AccountErrorCodes.ValidationFailed, problem.Extensions[AccountProblems.CodeKey]);
            Assert.Equal(new[] { "PasswordTooShort" }, ((IDictionary<string, string[]>)problem.Extensions[AccountProblems.ErrorsKey]!)["password"]);
        }

        [Fact]
        public void PasswordPolicyFailed_with_no_errors_still_carries_an_empty_password_list()
        {
            var problem = Assert.IsAssignableFrom<ProblemDetails>(AccountProblems.PasswordPolicyFailed(Http(), Array.Empty<IdentityError>()).Value);

            Assert.Empty(((IDictionary<string, string[]>)problem.Extensions[AccountProblems.ErrorsKey]!)["password"]);
        }

        [Fact]
        public void PasswordPolicyFailed_reports_repeated_codes_once()
        {
            var e = new IdentityError { Code = "PasswordRequiresDigit" };
            var problem = Assert.IsAssignableFrom<ProblemDetails>(AccountProblems.PasswordPolicyFailed(Http(), new[] { e, e, e }).Value);

            Assert.Equal(new[] { "PasswordRequiresDigit" }, ((IDictionary<string, string[]>)problem.Extensions[AccountProblems.ErrorsKey]!)["password"]);
        }

        [Fact]
        public void PasswordPolicyFailed_with_only_blank_codes_carries_an_empty_password_list()
        {
            var result = AccountProblems.PasswordPolicyFailed(Http(),
                new[] { new IdentityError { Code = "" }, new IdentityError { Code = null! } });

            Assert.Equal(400, result.StatusCode);
            var problem = Assert.IsAssignableFrom<ProblemDetails>(result.Value);
            Assert.Empty(((IDictionary<string, string[]>)problem.Extensions[AccountProblems.ErrorsKey]!)["password"]);
        }

        // ---------------- PasswordErrors ----------------

        [Fact]
        public void PasswordErrors_drops_null_and_empty_codes()
        {
            var errors = AccountProblems.PasswordErrors(new[]
            {
                new IdentityError { Code = null! },
                new IdentityError { Code = "" },
                new IdentityError { Code = "PasswordTooShort" },
            });

            Assert.Equal(new[] { "PasswordTooShort" }, errors["password"]);
        }

        [Fact]
        public void PasswordErrors_of_null_is_refused()
            => Assert.Throws<ArgumentNullException>(() => AccountProblems.PasswordErrors(null!));

        [Fact]
        public void PasswordErrors_of_nothing_is_an_empty_password_list()
            => Assert.Empty(AccountProblems.PasswordErrors(Array.Empty<IdentityError>())["password"]);

        [Fact]
        public void PasswordErrors_keeps_the_order_of_first_appearance()
            => Assert.Equal(new[] { "B", "A" }, AccountProblems.PasswordErrors(new[]
            {
                new IdentityError { Code = "B" }, new IdentityError { Code = "A" }, new IdentityError { Code = "B" },
            })["password"]);
    }
}
