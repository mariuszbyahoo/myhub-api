using System.Linq;
using System.Security.Claims;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DTOs.Films;
using Xunit;

namespace MyHub.VideoHosting.Tests.Creator
{
    public class RoleClaimsCreatorTests
    {
        private static ClaimsPrincipal Principal(string? id, params string[] roles) =>
            new(new ClaimsIdentity(
                (id == null ? Enumerable.Empty<Claim>() : new[] { new Claim(ClaimTypes.NameIdentifier, id) })
                .Concat(roles.Select(r => new Claim(ClaimTypes.Role, r))), "Test"));

        [Fact]
        public void Creator_is_seeded_with_the_other_roles_and_admitted_by_the_film_manager_gate()
        {
            Assert.Contains(RoleNames.Creator, RoleNames.All);
            Assert.Equal(new[] { "admin", "subscriber", "nonsubscriber", "creator" }, RoleNames.All);
            var gate = RoleNames.FilmManagers.Split(',');
            Assert.Contains("creator", gate);
            Assert.Contains("admin", gate);
            Assert.DoesNotContain("subscriber", gate);
            Assert.DoesNotContain("nonsubscriber", gate);
        }

        [Theory]
        [InlineData("subscriber,creator", true)]
        [InlineData("nonsubscriber, CREATOR", true)]
        [InlineData("nonsubscriber", false)]
        [InlineData("creators", false)] // exact, never a substring match
        [InlineData(null, false)]
        public void ContainsRole_is_exact_and_case_insensitive(string? roles, bool expected) =>
            Assert.Equal(expected, RoleClaims.ContainsRole(roles, RoleNames.Creator));

        [Fact]
        public void UserId_is_the_lower_cased_name_identifier()
        {
            Assert.Equal("aaaaaaaa-0000-0000-0000-00000000000a",
                RoleClaims.UserId(Principal("AAAAAAAA-0000-0000-0000-00000000000A")));
            Assert.Null(RoleClaims.UserId(Principal(null)));
        }

        [Fact]
        public void Canonical_role_of_a_creator_stays_the_subscription_tier()
        {
            var p = Principal("x", "nonsubscriber", "creator");
            Assert.Equal("nonsubscriber", RoleClaims.CanonicalRole(p));
            Assert.True(RoleClaims.HasRole(p, RoleNames.Creator));
            Assert.False(RoleClaims.IsAdmin(p));
            Assert.Equal(new[] { "nonsubscriber", "creator" }, RoleClaims.AllRoles(p));
        }

        [Theory]
        [InlineData("aaaa", "AAAA", true)]
        [InlineData("aaaa", "bbbb", false)]
        [InlineData(null, "aaaa", false)] // unowned = admin-managed, nobody owns it
        [InlineData("aaaa", null, false)]
        public void FilmOwnership_compares_ids_case_insensitively(string? owner, string? caller, bool expected) =>
            Assert.Equal(expected, new FilmOwnership(System.Guid.Empty, owner).IsOwnedBy(caller));
    }
}
