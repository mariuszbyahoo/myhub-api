using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class EntitlementRepository : IEntitlementRepository
    {
        private readonly AppDbContext _ctx;
        public EntitlementRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        public async Task<Guid> AddEntitlement(string userId, ContentTargetType targetType, Guid targetId, string stripePriceId,
            string paymentReference, DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null)
        {
            var dao = new Entitlement
            {
                UserId = userId,
                TargetType = targetType,
                TargetId = targetId,
                StripePriceId = stripePriceId,
                PaymentReference = paymentReference,
                GrantedAtUtc = DateTime.UtcNow,
                // Always written (never left NULL) — the resolver denies on NULL, so an unset value would
                // be paid-no-access. The caller computes it from the cooling-off mode.
                AccessFromUtc = accessFromUtc,
                ConsentRecordedUtc = consentRecordedUtc,
                WaiverVersion = waiverVersion
            };
            _ctx.Entitlements.Add(dao);
            await _ctx.SaveChangesAsync();
            return dao.Id;
        }

        public async Task<bool> HasVideoEntitlement(string userId, Guid videoId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;
            // CASE-INSENSITIVE match: Entitlement.UserId is stored lowercase (AspNetUsers.Id), but the
            // resolver receives the userId from the JWT `nameid` claim which JwtGenerator UPPER-cases.
            // A case-sensitive compare here silently denies every entitlement (paid-no-access). Mirrors
            // UsersRepository.IsUserSubscriber, which lowercases both sides.
            var loweredUserId = userId.ToLower();
            // One clock reading for both queries, so a video- and a collection-entitlement can't be
            // judged against two different "now"s.
            var nowUtc = DateTime.UtcNow;

            var video = await _ctx.VideosMetadata.AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => new { v.Id, v.CollectionId })
                .FirstOrDefaultAsync();
            if (video == null) return false;

            // Per-video entitlement. The date/withdrawn terms are the SERVER-SIDE cooling-off enforcement:
            // a DelayedAccess grant exists in the table from the moment of purchase but does not open the
            // content until AccessFromUtc, and a withdrawn grant stops opening it immediately. A NULL
            // AccessFromUtc is deliberately NOT accessible — the migration backfilled every pre-existing
            // row and AddEntitlement always writes it, so NULL can only mean an unknown-provenance row.
            var hasVideo = await _ctx.Entitlements.AsNoTracking().AnyAsync(e =>
                e.UserId.ToLower() == loweredUserId && e.TargetType == ContentTargetType.Video && e.TargetId == videoId
                && e.WithdrawnAtUtc == null && e.AccessFromUtc != null && e.AccessFromUtc <= nowUtc);
            if (hasVideo) return true;

            // Per-collection entitlement — ONLY for videos that belong to a (non-null) collection.
            // A collection entitlement never unlocks a null-collection (default) video.
            if (video.CollectionId.HasValue)
            {
                var hasCollection = await _ctx.Entitlements.AsNoTracking().AnyAsync(e =>
                    e.UserId.ToLower() == loweredUserId && e.TargetType == ContentTargetType.Collection && e.TargetId == video.CollectionId.Value
                    && e.WithdrawnAtUtc == null && e.AccessFromUtc != null && e.AccessFromUtc <= nowUtc);
                if (hasCollection) return true;
            }

            return false;
        }

        public async Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds)
        {
            var empty = (IReadOnlySet<Guid>)new HashSet<Guid>();
            // Anonymous viewer (or nothing to score) -> nothing is owned. Never leaks a flag to a caller
            // with no identity.
            if (string.IsNullOrWhiteSpace(userId) || videoIds == null || videoIds.Count == 0) return empty;

            // Same case-insensitive compare as HasVideoEntitlement — the JWT `nameid` claim is UPPER-cased
            // while Entitlement.UserId holds the lowercase AspNetUsers.Id.
            var loweredUserId = userId.ToLower();
            var ids = videoIds.Distinct().ToList();

            // Collection membership for the whole batch, read from VideoMetadata.CollectionId — the SAME
            // single source of truth HasVideoEntitlement resolves per video, just fetched once for the page.
            var videos = await _ctx.VideosMetadata.AsNoTracking()
                .Where(v => ids.Contains(v.Id))
                .Select(v => new { v.Id, v.CollectionId })
                .ToListAsync();
            if (videos.Count == 0) return empty;

            var collectionIds = videos.Where(v => v.CollectionId.HasValue)
                .Select(v => v.CollectionId!.Value).Distinct().ToList();

            // ONE query for every entitlement of this viewer that could cover anything in the batch: the
            // batch's videos (direct) or the collections those videos belong to. WithdrawnAtUtc == null is
            // the ONLY activeness term here — AccessFromUtc is intentionally not consulted, because a
            // purchase inside its cooling-off window is still a purchase (see the interface doc).
            var covering = await _ctx.Entitlements.AsNoTracking()
                .Where(e => e.UserId.ToLower() == loweredUserId && e.WithdrawnAtUtc == null
                    && ((e.TargetType == ContentTargetType.Video && ids.Contains(e.TargetId))
                        || (e.TargetType == ContentTargetType.Collection && collectionIds.Contains(e.TargetId))))
                .Select(e => new { e.TargetType, e.TargetId })
                .ToListAsync();

            var ownedVideos = covering.Where(e => e.TargetType == ContentTargetType.Video)
                .Select(e => e.TargetId).ToHashSet();
            var ownedCollections = covering.Where(e => e.TargetType == ContentTargetType.Collection)
                .Select(e => e.TargetId).ToHashSet();

            return videos
                // A collection entitlement covers ONLY videos that actually belong to a (non-null)
                // collection — the pinned rule HasVideoEntitlement enforces with its CollectionId.HasValue
                // guard, so a default (ungrouped) video is never owned by owning some collection.
                .Where(v => ownedVideos.Contains(v.Id)
                    || (v.CollectionId.HasValue && ownedCollections.Contains(v.CollectionId.Value)))
                .Select(v => v.Id)
                .ToHashSet();
        }

        public async Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return Array.Empty<EntitlementInfo>();
            var loweredUserId = userId.ToLower();
            return await _ctx.Entitlements.AsNoTracking()
                .Where(e => e.UserId.ToLower() == loweredUserId)
                .OrderByDescending(e => e.GrantedAtUtc)
                // Deliberately UNFILTERED: this is the owned-content/history view, so a pending
                // (cooling-off) and a withdrawn grant both belong in it — the dates below tell the caller
                // which is which. Access decisions go through HasVideoEntitlement, never through this.
                .Select(e => new EntitlementInfo
                {
                    Id = e.Id,
                    TargetType = e.TargetType,
                    TargetId = e.TargetId,
                    StripePriceId = e.StripePriceId,
                    GrantedAtUtc = e.GrantedAtUtc,
                    AccessFromUtc = e.AccessFromUtc,
                    WithdrawnAtUtc = e.WithdrawnAtUtc
                })
                .ToListAsync();
        }

        public async Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId)
        {
            if (entitlementId == Guid.Empty || string.IsNullOrWhiteSpace(userId)) return null;
            // Same case-insensitive compare as HasVideoEntitlement: the JWT `nameid` claim is UPPER-cased
            // by JwtGenerator while Entitlement.UserId holds the lowercase AspNetUsers.Id. A
            // case-sensitive compare here would report every buyer's own purchase as "not found".
            var loweredUserId = userId.ToLower();
            // The ownership term is part of the QUERY, not a post-fetch check — the row for another user
            // is never loaded, so it cannot be refunded by a mistaken later edit.
            return await _ctx.Entitlements.AsNoTracking()
                .Where(e => e.Id == entitlementId && e.UserId.ToLower() == loweredUserId)
                .Select(e => new WithdrawableEntitlement
                {
                    Id = e.Id,
                    UserId = e.UserId,
                    PaymentReference = e.PaymentReference,
                    GrantedAtUtc = e.GrantedAtUtc,
                    AccessFromUtc = e.AccessFromUtc,
                    WithdrawnAtUtc = e.WithdrawnAtUtc
                })
                .FirstOrDefaultAsync();
        }

        public async Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference)
        {
            if (string.IsNullOrWhiteSpace(paymentReference)) return null;
            return await _ctx.Entitlements.AsNoTracking()
                .Where(e => e.PaymentReference == paymentReference)
                .Select(e => new WithdrawableEntitlement
                {
                    Id = e.Id,
                    UserId = e.UserId,
                    PaymentReference = e.PaymentReference,
                    GrantedAtUtc = e.GrantedAtUtc,
                    AccessFromUtc = e.AccessFromUtc,
                    WithdrawnAtUtc = e.WithdrawnAtUtc
                })
                .FirstOrDefaultAsync();
        }

        public async Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc)
        {
            if (entitlementId == Guid.Empty) return false;
            // Tracked read (not AsNoTracking) — this one writes. The WithdrawnAtUtc == null term makes the
            // write conditional on the row still being ACTIVE, so two concurrent withdraws cannot both
            // succeed: the loser gets false and its caller reports already-withdrawn instead of stamping
            // a second timestamp over the first.
            var dao = await _ctx.Entitlements
                .FirstOrDefaultAsync(e => e.Id == entitlementId && e.WithdrawnAtUtc == null);
            if (dao == null) return false;

            dao.WithdrawnAtUtc = withdrawnAtUtc;
            await _ctx.SaveChangesAsync();
            return true;
        }
    }
}
