using System.Reflection;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>Every state-changing action checks the Origin, so a new endpoint cannot ship without the CSRF layers.</summary>
    public class CsrfCoverageTests
    {
        // Open to anonymous callers, each with its own rate limit. An inquiry reads no cookie; a view report reads the
        // stac only to attribute the view, so a forged one counts a view and nothing else.
        private static readonly string[] WithoutOriginCheck =
        {
            "FilmViewsController.RecordView",
            "PageInquiriesController.PostForm",
            "PageInquiriesController.PostJson",
        };

        private static readonly string[] Safe = { "GET", "HEAD", "OPTIONS" };

        private static IEnumerable<MethodInfo> StateChangingActions() =>
            typeof(RequireSpaOriginAttribute).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().SelectMany(a => a.HttpMethods).Except(Safe).Any());

        private static string Name(MethodInfo m) => $"{m.DeclaringType!.Name}.{m.Name}";

        private static RequireSpaOriginAttribute? Check(MethodInfo m) =>
            m.GetCustomAttribute<RequireSpaOriginAttribute>() ?? m.DeclaringType!.GetCustomAttribute<RequireSpaOriginAttribute>();

        [Fact]
        public void Every_state_changing_action_requires_the_spa_origin()
        {
            var unprotected = StateChangingActions().Where(m => Check(m) == null).Select(Name).Order().ToArray();

            Assert.Equal(WithoutOriginCheck.Order(), unprotected);
        }

        [Fact]
        public void Only_the_token_endpoint_goes_without_the_csrf_header()
        {
            var originOnly = StateChangingActions().Where(m => Check(m)?.OriginOnly == true).Select(Name);

            Assert.Equal(new[] { "AuthController.Token" }, originOnly);
        }
    }
}
