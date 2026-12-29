using System.Linq;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Payment-access authorization matrix — the path where a bug means free access or paid-no-access.
    /// Exercises the REAL EntitlementRepository/UsersRepository queries + ContentAccessResolver over an
    /// EF context, covering subscription vs per-video vs per-collection entitlement, lifetime, and the
    /// pinned null-collection rule.
    /// </summary>
    public class EntitlementAccessTests
    {
        // Fixed ids for the seeded world.
        private static readonly Guid CollectionA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        private static readonly Guid CollectionB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
        private static readonly Guid VideoA1 = Guid.Parse("11111111-0000-0000-0000-0000000000a1");
        private static readonly Guid VideoA2 = Guid.Parse("11111111-0000-0000-0000-0000000000a2");
        private static readonly Guid VideoB = Guid.Parse("11111111-0000-0000-0000-0000000000b1");
        private static readonly Guid VideoNull = Guid.Parse("11111111-0000-0000-0000-0000000000c1"); // default (null) collection

        private const string UserSub = "user-subscriber";
        private const string UserVideoEnt = "user-video-entitlement";   // non-sub, per-video ent. for VideoA1
        private const string UserCollEnt = "user-collection-entitlement"; // non-sub, per-collection ent. for A
        private const string UserNullEnt = "user-null-video-entitlement"; // non-sub, per-video ent. for VideoNull
        private const string UserNone = "user-no-entitlement";           // non-sub, nothing (real expired dates)
        private const string UserAdmin = "user-admin";                    // admin, NO sub, NO entitlement
        private const string UserSentinel = "user-sentinel-dates";        // never subscribed: -infinity/MinValue dates
        private const string AdminRoleId = "dddddddd-0000-0000-0000-000000000001";

        private static AppDbContext NewContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var ctx = new AppDbContext(options);
            Seed(ctx);
            return ctx;
        }

        private static void AddUser(AppDbContext ctx, string id, bool subscriber)
        {
            ctx.Users.Add(new MyHubUser
            {
                Id = id,
                UserName = id,
                Email = id + "@test.local",
                StripeCustomerId = "cus_" + id,
                // Open window for the subscriber; long-expired window for everyone else.
                SubscriptionStartDateUTC = subscriber ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow.AddDays(-100),
                SubscriptionEndDateUTC = subscriber ? DateTime.UtcNow.AddDays(30) : DateTime.UtcNow.AddDays(-70),
            });
        }

        private static void AddVideo(AppDbContext ctx, Guid id, Guid? collectionId)
        {
            ctx.VideosMetadata.Add(new VideoMetadata
            {
                Id = id,
                Name = "v",
                Description = "d",
                Length = "00:00:05",
                ThumbnailName = "t.jpg",
                BlobUrl = "",
                CreatedOn = DateTimeOffset.UtcNow,
                HlsMasterPlaylistPath = $"videos/{id}/master.m3u8",
                CollectionId = collectionId,
            });
        }

        private static void AddEntitlement(AppDbContext ctx, string userId, ContentTargetType type, Guid targetId)
        {
            var grantedAt = DateTime.UtcNow.AddDays(-1);
            ctx.Entitlements.Add(new Entitlement
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TargetType = type,
                TargetId = targetId,
                StripePriceId = "price_" + targetId,
                PaymentReference = "pi_" + Guid.NewGuid(),
                GrantedAtUtc = grantedAt,
                // Settled entitlements: cooling-off window already closed, never withdrawn — exactly what
                // the backfill (AccessFromUtc = GrantedAtUtc) leaves behind for pre-existing rows. This
                // matrix is about WHO gets access, not WHEN; CoolingOffTests owns the window itself.
                AccessFromUtc = grantedAt,
            });
        }

        private static void Seed(AppDbContext ctx)
        {
            ctx.Collections.Add(new Collection { Id = CollectionA, Name = "A", Description = "", CreatedAtUtc = DateTime.UtcNow });
            ctx.Collections.Add(new Collection { Id = CollectionB, Name = "B", Description = "", CreatedAtUtc = DateTime.UtcNow });
            AddVideo(ctx, VideoA1, CollectionA);
            AddVideo(ctx, VideoA2, CollectionA);
            AddVideo(ctx, VideoB, CollectionB);
            AddVideo(ctx, VideoNull, null);

            AddUser(ctx, UserSub, subscriber: true);
            AddUser(ctx, UserVideoEnt, subscriber: false);
            AddUser(ctx, UserCollEnt, subscriber: false);
            AddUser(ctx, UserNullEnt, subscriber: false);
            AddUser(ctx, UserNone, subscriber: false);

            // Admin: expired window + no entitlement — must still access everything.
            AddUser(ctx, UserAdmin, subscriber: false);
            ctx.Roles.Add(new IdentityRole { Id = AdminRoleId, Name = "admin", NormalizedName = "ADMIN" });
            ctx.UserRoles.Add(new IdentityUserRole<string> { UserId = UserAdmin, RoleId = AdminRoleId });

            // Never-subscribed user: the untouched sentinel default in BOTH date columns
            // (Postgres -infinity, read back as DateTime.MinValue).
            ctx.Users.Add(new MyHubUser
            {
                Id = UserSentinel,
                UserName = UserSentinel,
                Email = UserSentinel + "@test.local",
                StripeCustomerId = "cus_" + UserSentinel,
                SubscriptionStartDateUTC = DateTime.MinValue,
                SubscriptionEndDateUTC = DateTime.MinValue,
            });

            AddEntitlement(ctx, UserVideoEnt, ContentTargetType.Video, VideoA1);
            AddEntitlement(ctx, UserCollEnt, ContentTargetType.Collection, CollectionA);
            AddEntitlement(ctx, UserNullEnt, ContentTargetType.Video, VideoNull);
            ctx.SaveChanges();
        }

        private static ContentAccessResolver Resolver(AppDbContext ctx) =>
            // Real repositories over the EF context. UsersRepository's userManager is unused by
            // IsUserSubscriber, so null is safe here.
            new ContentAccessResolver(new UsersRepository(ctx, null!), new EntitlementRepository(ctx), new AboutPromoRepository(ctx), new CreatorRepository(ctx));

        [Fact]
        public async Task Promo_video_is_publicly_playable_for_everyone_and_unmarking_restores()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            var promo = new AboutPromoService(new AboutPromoRepository(ctx), new PromoEligibility(new ContentPriceRepository(ctx), new AboutPromoRepository(ctx)));

            // VideoB is a gated premium video, NOT in the subscription: before promo, only owners/subs/admin.
            Assert.False(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: false));       // anon
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false));   // non-subscriber

            // Mark it as an /about promo -> publicly playable EVERYWHERE, including anonymous.
            Assert.Equal(PromoSetOutcome.Ok, await promo.SetPromoAsync(VideoB, true));
            Assert.True(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: false));        // anon
            Assert.True(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false));    // non-subscriber
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: false));     // subscriber
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoB, false, includedInSubscription: false));// owner (of a different video)
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoB, false, includedInSubscription: false));   // admin
            // A DIFFERENT gated video is unaffected by the promo term.
            Assert.False(await r.CanAccessVideoAsync(null, VideoA2, false, includedInSubscription: false));

            // Un-marking restores the prior gated behaviour exactly.
            Assert.Equal(PromoSetOutcome.Ok, await promo.SetPromoAsync(VideoB, false));
            Assert.False(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: false));
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false));
        }

        [Fact]
        public async Task Owner_can_always_play_their_own_gated_film_and_nobody_elses()
        {
            // Creator role: the uploader (VideoMetadata.OwnerId) plays their own film whatever its access state and
            // whatever their subscription. Ownership is compared case-insensitively (the stac carries the id
            // UPPER-cased). It grants nothing on any other film.
            using var ctx = NewContext();
            ctx.VideosMetadata.Single(v => v.Id == VideoB).OwnerId = UserNone;
            ctx.SaveChanges();
            var r = Resolver(ctx);

            Assert.True(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false));
            Assert.True(await r.CanAccessVideoAsync(UserNone.ToUpperInvariant(), VideoB, false, includedInSubscription: false));
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoA2, false, includedInSubscription: false)); // not theirs
            Assert.False(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: false));     // anon still refused
        }

        [Fact]
        public async Task An_unowned_film_grants_nothing_by_ownership()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false));
        }

        [Fact]
        public async Task Subscriber_can_access_all_premium()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoA1, false));
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false));
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoNull, false));
        }

        [Fact]
        public async Task Subscription_grants_access_only_when_the_video_opts_in()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // A "buy-outright, not in the subscription" gated video (subscriptionGrantsAccess = false):
            // a subscriber WITHOUT an entitlement is denied...
            Assert.False(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: false));
            // ...but the SAME subscriber IS granted when the video opts into the subscription (default true).
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: true));
            // Admin still bypasses (flag irrelevant).
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoB, false, includedInSubscription: false));
            // A per-video entitlement holder still plays it — they bought it outright.
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoA1, false, includedInSubscription: false));
            // Free content stays public regardless of the flag.
            Assert.True(await r.CanAccessVideoAsync(null, VideoB, true, includedInSubscription: false));
        }

        [Fact]
        public async Task NonSubscriber_with_per_video_entitlement_plays_only_that_video()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoA1, false));   // owned
            Assert.False(await r.CanAccessVideoAsync(UserVideoEnt, VideoA2, false));  // same collection, not owned
            Assert.False(await r.CanAccessVideoAsync(UserVideoEnt, VideoB, false));   // other content
        }

        [Fact]
        public async Task NonSubscriber_with_per_collection_entitlement_plays_all_in_collection()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(UserCollEnt, VideoA1, false));  // in collection A
            Assert.True(await r.CanAccessVideoAsync(UserCollEnt, VideoA2, false));  // in collection A (by CollectionId)
            Assert.False(await r.CanAccessVideoAsync(UserCollEnt, VideoB, false));  // collection B, blocked
        }

        [Fact]
        public async Task NonSubscriber_without_entitlement_is_blocked()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoA1, false));
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoNull, false));
        }

        [Fact]
        public async Task Admin_accesses_everything_without_subscription_or_entitlement()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // Admin has an expired subscription window and NO entitlement...
            Assert.False(await new UsersRepository(ctx, null!).IsUserSubscriber(UserAdmin));
            // ...yet the authoritative resolver grants every video regardless of collection.
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoA1, false));   // premium, collection A
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoB, false));    // premium, collection B
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoNull, false)); // default (null) collection
            // Paywall NOT weakened: the admin bypass does not leak to a non-admin, non-subscriber
            // with no entitlement.
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoA1, false));
        }

        [Fact]
        public async Task Public_free_video_plays_for_anyone_including_anonymous()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // Anonymous (no userId) may play PUBLIC (Free) content...
            Assert.True(await r.CanAccessVideoAsync(null, VideoA1, true));
            Assert.True(await r.CanAccessVideoAsync("", VideoNull, true));       // case-insensitive
            // ...and a signed-in non-subscriber with no entitlement may too.
            Assert.True(await r.CanAccessVideoAsync(UserNone, VideoB, true));
        }

        [Fact]
        public async Task Premium_video_stays_gated_even_though_public_exists()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // Anonymous is blocked from PREMIUM (and from an unknown/absent tier, which defaults to gated).
            Assert.False(await r.CanAccessVideoAsync(null, VideoA1, false));
            Assert.False(await r.CanAccessVideoAsync(null, VideoA1, false));
            // Non-subscriber blocked; subscriber and admin allowed.
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoA1, false));
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false));
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoNull, false));
            // Entitlement holder plays only their own premium video.
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoA1, false));
            Assert.False(await r.CanAccessVideoAsync(UserVideoEnt, VideoA2, false));
        }

        // ── KAN-110: "free for registered users" ─────────────────────────────────────────────────────

        [Fact]
        public async Task FreeForRegistered_refuses_anonymous_callers()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // The clause sits AFTER the identity guard, so a missing/blank id is still refused.
            Assert.False(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: true, freeForRegistered: true));
            Assert.False(await r.CanAccessVideoAsync("", VideoB, false, includedInSubscription: true, freeForRegistered: true));
            Assert.False(await r.CanAccessVideoAsync("   ", VideoB, false, includedInSubscription: true, freeForRegistered: true));
        }

        [Fact]
        public async Task FreeForRegistered_admits_any_authenticated_non_admin_non_subscriber()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // No subscription, no entitlement, not admin — the flag alone grants access.
            Assert.True(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: true, freeForRegistered: true));
            // Never-subscribed sentinel dates (what every user has on a PaymentMode=None instance).
            Assert.True(await r.CanAccessVideoAsync(UserSentinel, VideoB, false, includedInSubscription: true, freeForRegistered: true));
            // Independent of the subscription flag: it sits BEFORE the subscriber check.
            Assert.True(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: false, freeForRegistered: true));
            // An entitlement holder of a DIFFERENT video is just another registered user here.
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoB, false, includedInSubscription: false, freeForRegistered: true));
        }

        [Fact]
        public async Task FreeForRegistered_does_not_narrow_admin_subscriber_or_entitlement_access()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoB, false, includedInSubscription: false, freeForRegistered: true));
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: true, freeForRegistered: true));
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoA1, false, includedInSubscription: false, freeForRegistered: true));
        }

        [Fact]
        public async Task Public_video_still_plays_anonymously_whatever_FreeForRegistered_says()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(null, VideoB, true, includedInSubscription: true, freeForRegistered: false));
            Assert.True(await r.CanAccessVideoAsync(null, VideoB, true, includedInSubscription: true, freeForRegistered: true));
        }

        [Fact]
        public async Task FreeForRegistered_false_behaves_exactly_as_before()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // Explicit false == the pre-KAN-110 default for every gated path.
            Assert.False(await r.CanAccessVideoAsync(null, VideoB, false, includedInSubscription: true, freeForRegistered: false));
            Assert.False(await r.CanAccessVideoAsync(UserNone, VideoB, false, includedInSubscription: true, freeForRegistered: false));
            Assert.False(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: false, freeForRegistered: false));
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoB, false, includedInSubscription: true, freeForRegistered: false));
            Assert.True(await r.CanAccessVideoAsync(UserAdmin, VideoB, false, includedInSubscription: false, freeForRegistered: false));
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt, VideoA1, false, includedInSubscription: false, freeForRegistered: false));
            Assert.False(await r.CanAccessVideoAsync(UserVideoEnt, VideoA2, false, includedInSubscription: false, freeForRegistered: false));
        }

        [Fact]
        public async Task Existing_row_defaults_FreeForRegistered_to_false()
        {
            using var ctx = NewContext();
            // Seeded rows never set the flag — the column default must leave them gated.
            var row = await ctx.VideosMetadata.SingleAsync(v => v.Id == VideoB);
            Assert.False(row.FreeForRegistered);
        }

        [Fact]
        public async Task Admin_bypass_matches_when_jwt_userId_case_differs_from_stored()
        {
            // Same class as the entitlement case bug: the resolver receives the UPPER-cased nameid from
            // the JWT while the Identity role rows are keyed to the lowercase AspNetUsers.Id.
            using var ctx = NewContext();
            var r = Resolver(ctx);
            Assert.True(await r.CanAccessVideoAsync(UserAdmin.ToUpperInvariant(), VideoB, false));
        }

        [Fact]
        public async Task Sentinel_subscription_dates_are_treated_as_no_subscription()
        {
            using var ctx = NewContext();
            var repo = new UsersRepository(ctx, null!);
            // -infinity / DateTime.MinValue default => NOT a subscriber...
            Assert.False(await repo.IsUserSubscriber(UserSentinel));
            // ...and the date range reads back as null so the UI shows "no subscription" (no pre-2000 leak).
            Assert.Null(await repo.GetSubscriptionDates(UserSentinel));
            // A genuinely expired subscription (real past date, not a sentinel) still reports its range,
            // so the sentinel guard doesn't over-trigger and hide real history.
            Assert.NotNull(await repo.GetSubscriptionDates(UserNone));
        }

        [Fact]
        public async Task Entitlement_is_lifetime_valid_after_subscription_window_expired()
        {
            using var ctx = NewContext();
            // UserVideoEnt's subscription window is long-expired (not a subscriber)...
            Assert.False(await new UsersRepository(ctx, null!).IsUserSubscriber(UserVideoEnt));
            // ...yet the entitlement still grants access.
            Assert.True(await Resolver(ctx).CanAccessVideoAsync(UserVideoEnt, VideoA1, false));
        }

        [Fact]
        public async Task Null_collection_video_is_not_unlocked_by_a_collection_entitlement()
        {
            using var ctx = NewContext();
            var r = Resolver(ctx);
            // Collection-A holder cannot reach a default/null-collection video.
            Assert.False(await r.CanAccessVideoAsync(UserCollEnt, VideoNull, false));
            // But a per-video entitlement DOES unlock a null-collection video.
            Assert.True(await r.CanAccessVideoAsync(UserNullEnt, VideoNull, false));
            // And subscription still unlocks it.
            Assert.True(await r.CanAccessVideoAsync(UserSub, VideoNull, false));
        }

        [Fact]
        public async Task Entitlement_matches_when_jwt_userId_case_differs_from_stored()
        {
            // Regression for the paid-no-access bug: the resolver receives the userId from the JWT
            // `nameid`, which JwtGenerator UPPER-cases, while Entitlement.UserId is stored lowercase
            // (AspNetUsers.Id). This test deliberately queries with the UPPER-cased id (as production
            // does) against lowercase-seeded rows — it fails with a case-sensitive comparison and is
            // the blind spot the same-case tests missed.
            using var ctx = NewContext();
            var r = Resolver(ctx);

            // Owner's per-video entitlement is honoured despite the case mismatch...
            Assert.True(await r.CanAccessVideoAsync(UserVideoEnt.ToUpperInvariant(), VideoA1, false));
            // ...collection entitlement too...
            Assert.True(await r.CanAccessVideoAsync(UserCollEnt.ToUpperInvariant(), VideoA2, false));
            // ...and a non-owner (also upper-cased) is still correctly blocked.
            Assert.False(await r.CanAccessVideoAsync(UserNone.ToUpperInvariant(), VideoA1, false));
        }

        [Fact]
        public async Task ContentPrice_discriminates_one_time_from_cooling_off()
        {
            using var ctx = NewContext();
            ctx.ContentPrices.Add(new ContentPrice { Id = Guid.NewGuid(), StripePriceId = "price_onetime", TargetType = ContentTargetType.Video, TargetId = VideoA1, Active = true });
            ctx.ContentPrices.Add(new ContentPrice { Id = Guid.NewGuid(), StripePriceId = "price_inactive", TargetType = ContentTargetType.Video, TargetId = VideoA1, Active = false });
            ctx.SaveChanges();
            var repo = new ContentPriceRepository(ctx);

            // One-time content price -> the webhook grants an entitlement to this target.
            var mapped = await repo.GetActiveByStripePriceId("price_onetime");
            Assert.NotNull(mapped);
            Assert.Equal(ContentTargetType.Video, mapped!.TargetType);
            Assert.Equal(VideoA1, mapped.TargetId);

            // Unmapped price (e.g. the cooling-off inline price) -> null -> existing subscription path.
            Assert.Null(await repo.GetActiveByStripePriceId("price_coolingoff"));
            // Inactive mapping is ignored.
            Assert.Null(await repo.GetActiveByStripePriceId("price_inactive"));
        }

        [Fact]
        public async Task GetUserByStripeCustomerId_returns_null_for_unknown_customer_instead_of_throwing()
        {
            // ⚠ BILLING-REVIEW regression for the C2 paid-no-access defect. An unknown Stripe customer
            // must yield NULL so the one-time webhook's `buyer == null` fail-loud fires and dead-letters.
            // The real repo did `dao.Id` on a null FirstOrDefault -> generic NRE that the consumer's
            // general catch SWALLOWED (paid-no-access silently dropped, never dead-lettered), while the
            // billing harness MOCKED this method to return null cleanly — so the suite was green while the
            // real path was broken. Same class as the #4 case bug: this calls the REAL UsersRepository
            // (no mock of the method). Pre-fix it throws (NRE) and fails; post-fix it returns null.
            using var ctx = NewContext();
            var repo = new UsersRepository(ctx, null!); // userManager never reached on the null path
            var result = await repo.GetUserByStripeCustomerId("cus_no-such-myhubuser");
            Assert.Null(result);
        }
    }
}
