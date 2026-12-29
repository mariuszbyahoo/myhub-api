using System.Text.RegularExpressions;
using Hangfire;
using Hangfire.Common;

namespace MyHub.VideoHosting.DAL.Config
{
    /// <summary>
    /// Lets Hangfire load jobs that were stored before the CreativeCookies -> MyHub rename.
    ///
    /// WHY: Hangfire stores a job's declaring type and its parameter types as assembly-qualified names, e.g.
    /// <c>CreativeCookies.VideoHosting.Contracts.Infrastructure.Stripe.ICheckoutService, CreativeCookies.VideoHosting.Contracts,
    /// Version=1.0.0.0, ...</c>. After the rename no such type exists, so a job scheduled earlier (a cooling-off
    /// subscription is scheduled days ahead) would fail with a type-load error when it fires, and the buyer would never
    /// get the subscription. This resolver rewrites the old namespace/assembly prefix, then hands the name to
    /// Hangfire's own resolver. Names that never had the old prefix pass through unchanged, so jobs written by the new
    /// build resolve as before.
    ///
    /// Scope: types and assemblies of this solution only (every one of them started with <c>CreativeCookies.</c>). Third-party
    /// and framework names are never touched. Job ARGUMENTS carry no type names (no TypeNameHandling is configured).
    /// A job written by the NEW build carries new names and cannot be loaded by an OLD build; see the rollback note
    /// in the rename release notes.
    /// </summary>
    public static class HangfireLegacyTypeNames
    {
        private const string OldPrefix = "CreativeCookies.";
        private const string NewPrefix = "MyHub.";

        // Not preceded by a word character or a dot, so only a name that STARTS with the old token matches:
        // "CreativeCookies.X, ..." (type), ", CreativeCookies.X" (assembly) and "[[CreativeCookies.X" (generic argument).
        private static readonly Regex OldToken = new(@"(?<![\w.])CreativeCookies\.", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>Maps an old assembly-qualified type name to the new one. Null and empty are returned unchanged.</summary>
        public static string Map(string typeName) =>
            string.IsNullOrEmpty(typeName) ? typeName : OldToken.Replace(typeName, NewPrefix);

        /// <summary>The resolver registered with Hangfire: old names are mapped, then resolved by Hangfire's default resolver.</summary>
        public static Type Resolve(string typeName) => TypeHelper.DefaultTypeResolver(Map(typeName));

        /// <summary>Registers <see cref="Resolve"/> as the type resolver of this Hangfire configuration.</summary>
        public static IGlobalConfiguration UseLegacyTypeNames(this IGlobalConfiguration configuration) =>
            configuration.UseTypeResolver(Resolve);
    }
}
