namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// Authorization-scheme names as compile-time constants so they can be used in [Authorize]
    /// attributes (Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme is a static
    /// readonly field and therefore not valid in an attribute argument).
    /// </summary>
    public static class AuthSchemes
    {
        /// <summary>Mirrors IdentityConstants.ApplicationScheme ("Identity.Application").</summary>
        public const string IdentityApplication = "Identity.Application";
    }
}
