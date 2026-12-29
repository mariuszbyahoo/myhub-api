using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// Per-request content-access decision. Evaluated live against the store (admin role + subscription
    /// window + entitlements), NOT the cached JWT role claim, so admin rights and a freshly
    /// granted/expired purchase or subscription take effect immediately across the cookie/JWT split.
    /// This is THE authoritative access function — callers must not re-implement the admin bypass.
    /// </summary>
    public interface IContentAccessResolver
    {
        /// <summary>
        /// True if the caller may access the video. Public (Free) content is allowed for ANYONE,
        /// including an anonymous caller (null/empty userId). Otherwise the caller must be identified, and:
        /// free-for-registered OR admin OR an OPEN subscription window OR a per-video/per-collection
        /// entitlement (a collection entitlement never unlocks a null-collection video). Pass the video's
        /// access flags so access is judged here, in one place.
        /// </summary>
        Task<bool> CanAccessVideoAsync(string userId, Guid videoId, bool isPublic, bool includedInSubscription = true, bool freeForRegistered = false);
    }
}
