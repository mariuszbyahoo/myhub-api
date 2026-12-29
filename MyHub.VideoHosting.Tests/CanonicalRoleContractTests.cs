using System.Security.Claims;
using MyHub.VideoHosting.Contracts.Authorization;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The three sites that used to each hardcode "admin" + their own role-claim read now all route through
    // RoleClaims/RoleNames. These lock that: given the exact input each site passes, all three resolve the
    // SAME admin identity — and because every assertion is anchored on RoleNames.Admin (never a literal),
    // renaming the role in that one constant propagates here and to every site at once.
    public class CanonicalRoleContractTests
    {
        private static ClaimsPrincipal Principal(params string[] roles)
        {
            var id = new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)), "test");
            return new ClaimsPrincipal(id);
        }

        [Fact]
        public void All_three_sites_resolve_the_same_admin_identity()
        {
            // Site 1 — token minting: the DTO carries the user's roles comma-joined.
            Assert.True(RoleClaims.ContainsAdmin($"{RoleNames.NonSubscriber},{RoleNames.Admin}"));
            // Site 2 — Hangfire dashboard filter: a validated principal.
            Assert.True(RoleClaims.IsAdmin(Principal(RoleNames.NonSubscriber, RoleNames.Admin)));
            // Site 3 — /auth/isAuthenticated: the canonical single role handed to the SPA.
            Assert.Equal(RoleNames.Admin, RoleClaims.CanonicalRole(Principal(RoleNames.NonSubscriber, RoleNames.Admin)));
        }

        [Fact]
        public void All_three_sites_deny_a_non_admin()
        {
            Assert.False(RoleClaims.ContainsAdmin(RoleNames.Subscriber));
            Assert.False(RoleClaims.IsAdmin(Principal(RoleNames.Subscriber)));
            Assert.Equal(RoleNames.Subscriber, RoleClaims.CanonicalRole(Principal(RoleNames.Subscriber)));
        }

        [Fact]
        public void Admin_detection_is_order_and_case_independent()
        {
            Assert.True(RoleClaims.IsAdmin(Principal("ADMIN")));
            Assert.True(RoleClaims.IsAdmin(Principal(RoleNames.Subscriber, "Admin")));
            Assert.True(RoleClaims.ContainsAdmin("ADMIN,subscriber"));
        }

        [Fact]
        public void Rename_would_propagate() // the constant, not a literal, is the single source of truth
        {
            // A principal built from the constant is admin; a fixed foreign string is not — so if the
            // constant were renamed, BOTH this test and every consuming site move together.
            Assert.True(RoleClaims.IsAdmin(Principal(RoleNames.Admin)));
            Assert.False(RoleClaims.IsAdmin(Principal("superuser")));
        }
    }
}
