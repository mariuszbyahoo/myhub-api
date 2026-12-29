using System;
using System.Linq;
using System.Security.Claims;

namespace MyHub.VideoHosting.Contracts.Authorization
{
    /// <summary>The role vocabulary, in ONE place. Rename here and every consumer — token minting,
    /// /auth/isAuthenticated, the Hangfire dashboard filter, the "Admin" authorization policy — follows.
    /// Previously "admin" was a bare literal duplicated across all of them, free to drift.</summary>
    public static class RoleNames
    {
        public const string Admin = "admin";
        public const string Subscriber = "subscriber";
        public const string NonSubscriber = "nonsubscriber";
        /// <summary>Uploads films and manages (edit / access state / thumbnail / delete) ONLY the films they own.
        /// No access to users, settings, payments, Hangfire or any other admin surface.</summary>
        public const string Creator = "creator";

        /// <summary>Every role the app seeds at startup (idempotently).</summary>
        public static readonly string[] All = { Admin, Subscriber, NonSubscriber, Creator };

        /// <summary>[Authorize(Roles = ...)] value for endpoints a creator may reach at all. The per-film
        /// ownership decision is the <see cref="ManageFilmPolicy"/> resource policy, not this gate.</summary>
        public const string FilmManagers = "admin,ADMIN,creator,CREATOR";

        /// <summary>Name of the single authorization policy that gates admin-only surface.</summary>
        public const string AdminPolicy = "Admin";

        /// <summary>Resource-based policy (resource = FilmOwnership): admin -> any film; creator -> own films.</summary>
        public const string ManageFilmPolicy = "CanManageFilm";
    }

    /// <summary>The ONE way to read role identity off a claim string or a principal. Every site that decides
    /// "is this admin?" or "what is this caller's canonical role?" calls through here, so all sites resolve
    /// the SAME identity and can't disagree (the bug where an arbitrary FirstOrDefault role claim let an
    /// admin be treated as a non-admin).</summary>
    public static class RoleClaims
    {
        /// <summary>A single role name equals the admin role (case-insensitive).</summary>
        public static bool IsAdmin(string? role) =>
            !string.IsNullOrWhiteSpace(role) && string.Equals(role.Trim(), RoleNames.Admin, StringComparison.OrdinalIgnoreCase);

        /// <summary>A comma-joined role string (or single role) contains the admin role. Used at token
        /// minting, where the DTO carries all of a user's roles joined.</summary>
        public static bool ContainsAdmin(string? roles) =>
            !string.IsNullOrWhiteSpace(roles) && roles.Split(',').Any(IsAdmin);

        /// <summary>A comma-joined role string (or single role) contains <paramref name="role"/> (case-insensitive).</summary>
        public static bool ContainsRole(string? roles, string role) =>
            !string.IsNullOrWhiteSpace(roles) && roles.Split(',')
                .Any(r => string.Equals(r.Trim(), role, StringComparison.OrdinalIgnoreCase));

        /// <summary>The principal holds <paramref name="role"/> in ANY of its role claims (case-insensitive).</summary>
        public static bool HasRole(ClaimsPrincipal? user, string role) =>
            user != null && user.FindAll(ClaimTypes.Role).Any(c => ContainsRole(c.Value, role));

        /// <summary>Every role the principal holds, lower-cased and de-duplicated (claim order preserved).</summary>
        public static string[] AllRoles(ClaimsPrincipal? user) =>
            user == null ? Array.Empty<string>() : user.FindAll(ClaimTypes.Role)
                .SelectMany(c => c.Value.Split(','))
                .Select(r => r.Trim().ToLowerInvariant())
                .Where(r => r.Length > 0)
                .Distinct()
                .ToArray();

        /// <summary>The caller's user id as stored in AspNetUsers (lower-case). The stac JWT carries it
        /// UPPER-cased (JwtGenerator) while the Identity cookie carries it as stored, so every ownership
        /// write and comparison goes through here.</summary>
        public static string? UserId(ClaimsPrincipal? user)
        {
            var id = user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();
        }

        /// <summary>The principal holds the admin role in ANY of its role claims (order/count independent).
        /// Used by the Hangfire dashboard filter.</summary>
        public static bool IsAdmin(ClaimsPrincipal? user) =>
            user != null && user.FindAll(ClaimTypes.Role).Any(c => IsAdmin(c.Value));

        /// <summary>The caller's canonical single role for display/session — admin wins if present, else the
        /// first role claim. Used by /auth/isAuthenticated so the SPA's isAdmin never flickers on a
        /// multi-role user.</summary>
        public static string? CanonicalRole(ClaimsPrincipal? user)
        {
            if (user == null) return null;
            var roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
            return roles.Any(IsAdmin) ? RoleNames.Admin : roles.FirstOrDefault();
        }
    }
}
