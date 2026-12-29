using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>
    /// THE single authoritative "can this user access this content" decision. Access = public OR promo,
    /// else (identified callers only) free-for-registered OR admin OR owner OR active subscription OR a matching
    /// entitlement, evaluated per-request against the DB.
    /// Deliberately NOT derived from the cached JWT role claim (which conflates admin authority with
    /// subscription tier and can lag the DB by up to a token lifetime), so admin rights, entitlements
    /// and subscription changes are honoured immediately. Callers (controllers) must NOT re-implement
    /// the admin bypass — it lives here so it can't drift or be forgotten on a new endpoint.
    /// </summary>
    public class ContentAccessResolver : IContentAccessResolver
    {
        private readonly IUsersRepository _usersRepo;
        private readonly IEntitlementRepository _entitlementRepo;
        private readonly IAboutPromoRepository _promoRepo;
        private readonly ICreatorRepository _creatorRepo;

        public ContentAccessResolver(IUsersRepository usersRepo, IEntitlementRepository entitlementRepo, IAboutPromoRepository promoRepo,
            ICreatorRepository creatorRepo)
        {
            _usersRepo = usersRepo;
            _entitlementRepo = entitlementRepo;
            _promoRepo = promoRepo;
            _creatorRepo = creatorRepo;
        }

        public async Task<bool> CanAccessVideoAsync(string userId, Guid videoId, bool isPublic, bool includedInSubscription = true, bool freeForRegistered = false)
        {
            // Public content is viewable by ANYONE, including anonymous callers (no userId).
            if (isPublic) return true;
            // An /about promo film is publicly playable EVERYWHERE (incl. anonymous), so the /about carousel
            // plays for visitors. "Is promo" is derived by an EXISTS check on AboutPromoVideos — never a
            // stored column. This term sits BEFORE the identity guard so anonymous callers pass.
            if (await _promoRepo.IsPromoAsync(videoId)) return true;
            // Beyond public/promo, a caller must be identified.
            if (string.IsNullOrWhiteSpace(userId)) return false;
            // "Free for registered users": any identified caller may watch. Sits AFTER the identity guard
            // (anonymous is still refused) and BEFORE the subscriber check, so it never depends on
            // subscription state — on a PaymentMode=None instance no subscription dates are ever written.
            if (freeForRegistered) return true;
            // Admins access everything — subscription/entitlement state is irrelevant for them.
            if (await _usersRepo.IsUserAdmin(userId)) return true;
            // The film's owner (its uploader — the creator role) can always play their own film, whatever its
            // access state and whatever their subscription. Ownership, not role: decided from the stored OwnerId.
            if (await _creatorRepo.IsOwnerAsync(videoId, userId)) return true;
            // A subscription unlocks a gated video ONLY when the video is included in the subscription. A
            // "buy-outright, not in the subscription" video sets this false, so subscribers must own it via
            // an entitlement. Checked live (open date window).
            if (includedInSubscription && await _usersRepo.IsUserSubscriber(userId)) return true;
            // Otherwise, a per-video OR per-collection entitlement. This clause is UNCONDITIONAL — it never
            // consults the video's public/subscription state — which is what structurally guarantees a
            // one-time buyer keeps access forever, whatever the tier later becomes.
            return await _entitlementRepo.HasVideoEntitlement(userId, videoId);
        }
    }
}
