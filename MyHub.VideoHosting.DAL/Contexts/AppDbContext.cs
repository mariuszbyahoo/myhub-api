using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Contexts
{
    public class AppDbContext : IdentityDbContext<MyHubUser>
    {
        public DbSet<ClientException> ClientErrors { get; set; }
        public DbSet<OAuthClient> OAuthClients { get; set; }
        public DbSet<AllowedScope> AllowedScopes { get; set; }
        public DbSet<AuthorizationCode> AuthorizationCodes { get; set; }
        public DbSet<RefreshTokenDAO> RefreshTokens { get; set; }
        public DbSet<VideoMetadata> VideosMetadata { get; set; }
        public DbSet<StripeConfig> StripeConfig { get; set; }
        public DbSet<SubscriptionPlan> SubscriptionPlans { get; set; }
        public DbSet<AboutPageContent> AboutPageContent { get; set; }
        public DbSet<Address> Addresses { get; set; }
        public DbSet<Merchant> Merchant { get; set; }
        public DbSet<InvoiceNum> InvoiceNums { get; set; }
        public DbSet<WebsiteRegulations> Regulations { get; set; }
        public DbSet<WebsitePrivacyPolicy> PrivacyPolicies { get; set; }
        public DbSet<ProcessingJob> ProcessingJobs { get; set; }
        public DbSet<Collection> Collections { get; set; }
        public DbSet<Entitlement> Entitlements { get; set; }
        public DbSet<ContentPrice> ContentPrices { get; set; }
        public DbSet<FeaturedVideo> FeaturedVideos { get; set; }
        public DbSet<AboutPromoVideo> AboutPromoVideos { get; set; }
        public DbSet<MyHubSettings> MyHubSettings { get; set; }
        public DbSet<InstanceSecret> InstanceSecrets { get; set; }
        public DbSet<Page> Pages { get; set; }
        public DbSet<PageInquiry> PageInquiries { get; set; }
        public DbSet<Comment> Comments { get; set; }
        public DbSet<CommentReport> CommentReports { get; set; }
        public DbSet<Announcement> Announcements { get; set; }
        public DbSet<AnnouncementDismissal> AnnouncementDismissals { get; set; }
        public DbSet<AnnouncementSeedLog> AnnouncementSeedLog { get; set; }
        public DbSet<ProcessedStripeEvent> ProcessedStripeEvents { get; set; }
        public DbSet<VideoView> VideoViews { get; set; }
        public DbSet<VideoLike> VideoLikes { get; set; }
        public DbSet<WatchlistItem> WatchlistItems { get; set; }
        public DbSet<WatchProgress> WatchProgress { get; set; }

        private readonly TimeProvider? _clock;

        /// <param name="clock">The clock for the user timestamps (<see cref="UserTimestampRules"/>); null = <see cref="TimeProvider.System"/>.</param>
        public AppDbContext(DbContextOptions<AppDbContext> options, TimeProvider? clock = null) : base(options)
        {
            _clock = clock;
        }

        /// <summary>Every save stamps and guards the user timestamps first (<see cref="UserTimestampRules"/>).</summary>
        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            UserTimestampRules.Apply(ChangeTracker, (_clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        /// <inheritdoc cref="SaveChanges(bool)"/>
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            UserTimestampRules.Apply(ChangeTracker, (_clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            // Pin the Identity composite-key string columns to varchar(128) — the shape the initial
            // migration created. The Npgsql scaffolder otherwise re-emits them as `text` on every
            // `migrations add`, producing perpetual no-op AlterColumn drift. One place, so a probe migration
            // is empty. (These are key columns, so an over-128 value could never have existed anyway.)
            builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<string>>(b =>
            {
                b.Property(t => t.LoginProvider).HasColumnType("character varying(128)").HasMaxLength(128);
                b.Property(t => t.Name).HasColumnType("character varying(128)").HasMaxLength(128);
            });
            builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<string>>(b =>
            {
                b.Property(l => l.LoginProvider).HasColumnType("character varying(128)").HasMaxLength(128);
                b.Property(l => l.ProviderKey).HasColumnType("character varying(128)").HasMaxLength(128);
            });

            builder.Entity<MyHubUser>()
                .HasOne(u => u.Address)
                .WithOne(a => a.User)
                .HasForeignKey<Address>(a => a.UserId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            builder.Entity<WebsiteRegulations>().HasKey(r => r.Id);
            builder.Entity<WebsitePrivacyPolicy>().HasKey(r => r.Id);
            builder.Entity<MyHubUser>().Property(s => s.StripeCustomerId).IsRequired(false);
            builder.Entity<VideoMetadata>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                // Booleans with a store default: ValueGeneratedNever so EF always WRITES the value — else a
                // bool==false would be treated as unset and silently take the store default.
                o.Property(e => e.IsPublic).HasDefaultValue(false).ValueGeneratedNever();
                o.Property(e => e.IncludedInSubscription).HasDefaultValue(true).ValueGeneratedNever();
                o.Property(e => e.FreeForRegistered).HasDefaultValue(false).ValueGeneratedNever();
                // Optional collection membership. NULL = default collection (not purchasable as a unit).
                o.HasOne(v => v.Collection)
                    .WithMany()
                    .HasForeignKey(v => v.CollectionId)
                    .IsRequired(false)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            builder.Entity<Collection>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
            });

            // Comments (forward-port). No nav props (matches dev). Cascade from the video AND the user so a
            // deleted video or account takes its comments with it. Indexes on both FK columns for list/lookup.
            builder.Entity<Comment>(o =>
            {
                o.HasKey(c => c.Id);
                o.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
                o.HasIndex(c => c.VideoMetadataId);
                o.HasIndex(c => c.UserId);
                o.HasOne<VideoMetadata>()
                    .WithMany()
                    .HasForeignKey(c => c.VideoMetadataId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
                o.HasOne<MyHubUser>()
                    .WithMany()
                    .HasForeignKey(c => c.UserId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Comment reports. The UNIQUE (CommentId, ReporterUserId) index is the dedupe rule: one report
            // per person per comment, so POST /report is idempotent and the admin queue counts DISTINCT
            // reporters. Cascades from the comment and the reporter.
            builder.Entity<CommentReport>(o =>
            {
                o.HasKey(r => r.Id);
                o.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
                o.HasIndex(r => new { r.CommentId, r.ReporterUserId }).IsUnique();
                o.HasIndex(r => r.DismissedAt); // the admin queue filters on "still open"
                o.HasOne<Comment>()
                    .WithMany()
                    .HasForeignKey(r => r.CommentId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
                o.HasOne<MyHubUser>()
                    .WithMany()
                    .HasForeignKey(r => r.ReporterUserId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<VideoMetadata>(o =>
            {
                // Same store-default treatment as the other flags: ValueGeneratedNever so an explicit
                // false is written rather than silently taking the default.
                o.Property(e => e.CommentsEnabled).HasDefaultValue(true).ValueGeneratedNever();
                // KAN-164 catalog sort=views|likes: each index matches its ORDER BY exactly
                // (count DESC, CreatedOn DESC, Id ASC — the stable tiebreak), so a page is an index scan.
                o.HasIndex(e => new { e.ViewCount, e.CreatedOn, e.Id }, "IX_VideosMetadata_ViewCount_CreatedOn_Id")
                    .IsDescending(true, true, false);
                o.HasIndex(e => new { e.LikeCount, e.CreatedOn, e.Id }, "IX_VideosMetadata_LikeCount_CreatedOn_Id")
                    .IsDescending(true, true, false);
                // Creator role: the uploader owns the film. NULL = admin-managed (legacy rows, admin uploads
                // before ownership was recorded). Deleting the user hands the film back to admin (SET NULL)
                // rather than cascading the catalog away. Indexed for GET /Films/mine and the ownership check.
                o.HasIndex(e => e.OwnerId);
                o.HasOne<MyHubUser>()
                    .WithMany()
                    .HasForeignKey(e => e.OwnerId)
                    .IsRequired(false)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            builder.Entity<Entitlement>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                // Login required before purchase -> UserId is NOT NULL, FK to AspNetUsers.
                o.Property(e => e.UserId).IsRequired();
                o.HasOne<MyHubUser>()
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
                // Fast lookup for the access resolver.
                o.HasIndex(e => new { e.UserId, e.TargetType, e.TargetId });
                // Exactly ONE ACTIVE entitlement per user/target, enforced by the DB so a concurrent
                // webhook redelivery cannot slip a second grant past the app-level idempotency check.
                // FILTERED on WithdrawnAtUtc IS NULL, which is what makes the two things we also need
                // possible: withdrawn rows stay as history, and a buyer who withdrew may legally
                // re-purchase the same target later.
                // NAMED overload on purpose: an unnamed HasIndex over the same property set would
                // reconfigure the lookup index above instead of adding a second one, silently turning the
                // general-purpose index into a partial one (and leaving GetUserEntitlements, which does
                // NOT filter on WithdrawnAtUtc, without a usable index).
                o.HasIndex(e => new { e.UserId, e.TargetType, e.TargetId }, "IX_Entitlements_UserId_TargetType_TargetId_Active")
                    .IsUnique()
                    .HasFilter("\"WithdrawnAtUtc\" IS NULL");
            });

            builder.Entity<ContentPrice>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.HasIndex(e => e.StripePriceId);
                // At most ONE active price per target — enforced by the DB, so the "buyable" fact and the
                // buy-button are unambiguous and PremiumPriceControl can't stack a second active price.
                o.HasIndex(e => new { e.TargetType, e.TargetId })
                    .IsUnique()
                    .HasFilter("\"Active\" = true");
            });

            builder.Entity<FeaturedVideo>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                // One shelf entry per video.
                o.HasIndex(e => e.VideoMetadataId).IsUnique();
                // Ordering lookup.
                o.HasIndex(e => e.Position);
                // Deleting a video removes its shelf entry automatically (no dangling reference).
                o.HasOne(e => e.VideoMetadata)
                    .WithMany()
                    .HasForeignKey(e => e.VideoMetadataId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<AboutPromoVideo>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                // A film is a promo at most once (the sole "is promo" source of truth).
                o.HasIndex(e => e.VideosMetadataId).IsUnique();
                // Carousel ordering lookup.
                o.HasIndex(e => e.Position);
                // Deleting a film cascade-removes its promo row (no dangling reference).
                o.HasOne(e => e.VideoMetadata)
                    .WithMany()
                    .HasForeignKey(e => e.VideosMetadataId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Per-instance settings singleton. The typed model lives in ONE jsonb Data column (typed model
            // ⇄ JSON — adding a setting is a model property, never a migration). A CHECK constraint pins
            // every row to the fixed SingletonId, so the "exactly one row" invariant holds at the DB level.
            builder.Entity<MyHubSettings>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Data).HasColumnType("jsonb").IsRequired();
                o.ToTable(t => t.HasCheckConstraint("CK_MyHubSettings_Singleton",
                    $"\"Id\" = '{DAOs.MyHubSettings.SingletonId}'"));
            });

            // Per-instance encrypted secrets — one row per well-known Name (UNIQUE, so a write is an
            // upsert and a stale duplicate can never shadow the current value). Kept OUT of MyHubSettings
            // on purpose: that row is serialized wholesale to the admin settings endpoint, this one is
            // never returned by any endpoint at all. UpdatedByUserId is intentionally NOT an FK to
            // MyHubUser — a cascade would delete the client's credential along with the admin account
            // that happened to set it.
            builder.Entity<InstanceSecret>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.Property(e => e.Name).IsRequired();
                o.Property(e => e.CipherText).IsRequired();
                o.HasIndex(e => e.Name).IsUnique();
            });

            // Section Engine. A Page stores its two documents (draft/published) each as a single jsonb
            // column, (de)serialized through the SHARED SectionJson.Options — the exact options the
            // renderer uses — so the polymorphic Section[] round-trips identically. A ValueComparer keyed
            // on the serialized JSON lets EF snapshot/diff the mutable list correctly (documents are
            // treated as immutable snapshots, replaced wholesale on publish).
            var docConverter = new ValueConverter<List<Section>?, string?>(
                v => v == null ? null : JsonSerializer.Serialize(v, SectionJson.Options),
                v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<List<Section>>(v, SectionJson.Options));
            var docComparer = new ValueComparer<List<Section>?>(
                (a, b) => JsonSerializer.Serialize(a, SectionJson.Options) == JsonSerializer.Serialize(b, SectionJson.Options),
                v => v == null ? 0 : JsonSerializer.Serialize(v, SectionJson.Options).GetHashCode(),
                v => v == null ? null : JsonSerializer.Deserialize<List<Section>>(JsonSerializer.Serialize(v, SectionJson.Options), SectionJson.Options));

            builder.Entity<Page>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.Property(e => e.Slug).IsRequired();
                o.Property(e => e.Title).IsRequired();
                // Slug is the public address -> globally unique.
                o.HasIndex(e => e.Slug).IsUnique();
                // Exactly one home page per instance: a partial unique index over IsHome = true.
                o.HasIndex(e => e.IsHome).IsUnique().HasFilter("\"IsHome\" = true");
                o.Property(e => e.DraftDoc).HasColumnType("jsonb").HasConversion(docConverter, docComparer);
                o.Property(e => e.PublishedDoc).HasColumnType("jsonb").HasConversion(docConverter, docComparer);
                // Page-types redesign, phase 0: additive columns with DB-side defaults so existing rows
                // backfill (RenderMode stored as int; InAppCsr = 0). NavCategory/CleanUrl are nullable.
                o.Property(e => e.RenderMode).HasDefaultValue(PageRenderMode.InAppCsr);
                o.Property(e => e.ShowInNav).HasDefaultValue(false);
                o.Property(e => e.NavOrder).HasDefaultValue(0);
                o.Property(e => e.Theme).HasColumnType("jsonb").HasConversion(
                    v => v == null ? null : JsonSerializer.Serialize(v, SectionJson.Options),
                    v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<PageTheme>(v, SectionJson.Options),
                    new ValueComparer<PageTheme?>(
                        (a, b) => JsonSerializer.Serialize(a, SectionJson.Options) == JsonSerializer.Serialize(b, SectionJson.Options),
                        v => v == null ? 0 : JsonSerializer.Serialize(v, SectionJson.Options).GetHashCode(),
                        v => v == null ? null : JsonSerializer.Deserialize<PageTheme>(JsonSerializer.Serialize(v, SectionJson.Options), SectionJson.Options)));
                o.Property(e => e.Layout).HasDefaultValue(PageLayout.Standard);
            });

            // Inquiries hold personal data, so they go with their page instead of outliving it unseen.
            builder.Entity<PageInquiry>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.Property(e => e.SectionId).HasMaxLength(64).IsRequired();
                o.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
                o.HasOne<Page>().WithMany().HasForeignKey(e => e.PageId).IsRequired().OnDelete(DeleteBehavior.Cascade);
                o.HasIndex(e => new { e.PageId, e.CreatedUtc });
            });

            // Announcement text is BILINGUAL: each of Title/BodyMarkdown is one LocalizedText
            // (language code -> value) in one jsonb column, through the shared LocalizedText.StorageOptions
            // so what EF writes and what the API serializes are the same shape. The ValueComparer is NOT
            // optional — LocalizedText is a mutable Dictionary, and without one EF compares by REFERENCE,
            // so an admin edit that mutates the map in place (rather than assigning a new one) would be
            // snapshotted as unchanged and silently never saved. Same discipline as the Page documents above.
            var localizedConverter = new ValueConverter<LocalizedText?, string?>(
                v => v == null ? null : JsonSerializer.Serialize(v, LocalizedText.StorageOptions),
                v => string.IsNullOrWhiteSpace(v)
                    ? new LocalizedText()
                    : JsonSerializer.Deserialize<LocalizedText>(v, LocalizedText.StorageOptions) ?? new LocalizedText());
            var localizedComparer = new ValueComparer<LocalizedText?>(
                (a, b) => JsonSerializer.Serialize(a, LocalizedText.StorageOptions)
                          == JsonSerializer.Serialize(b, LocalizedText.StorageOptions),
                v => v == null ? 0 : JsonSerializer.Serialize(v, LocalizedText.StorageOptions).GetHashCode(),
                v => v == null
                    ? null
                    : JsonSerializer.Deserialize<LocalizedText>(
                        JsonSerializer.Serialize(v, LocalizedText.StorageOptions), LocalizedText.StorageOptions));

            // MyHub news. Three NEW tables, nothing existing touched, so the migration is safe to apply
            // automatically at container start while the previous build is still serving.
            builder.Entity<Announcement>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.Property(e => e.Title)
                    .HasColumnType("jsonb").HasConversion(localizedConverter, localizedComparer).IsRequired();
                o.Property(e => e.BodyMarkdown)
                    .HasColumnType("jsonb").HasConversion(localizedConverter, localizedComparer).IsRequired();
                // Store defaults on every enum + the audit timestamp, so a row inserted by anything that
                // bypassed the application still lands in a defined state. Audience defaults to the
                // NARROWEST value (AdminOnly) rather than the first one — a default that broadcasts to
                // viewers is the wrong way to fail.
                //
                // ValueGeneratedNever on the enums, and it is NOT cosmetic — it is the same trap already
                // documented on VideoMetadata.IsPublic above. With a store default, EF treats a property
                // still holding its CLR default as "unset" and sends DEFAULT instead of the value. Every
                // one of these enums has a meaningful member at ordinal 0, so without this an
                // Audience=Everyone (0) row would be written to the DB as AdminOnly (2) — an announcement
                // silently addressed to nobody but the admin. ValueGeneratedNever makes EF always WRITE
                // what the application set, leaving the store defaults to do their only real job: covering
                // an insert that did not come through here.
                o.Property(e => e.Kind).HasDefaultValue(AnnouncementKind.Release).ValueGeneratedNever();
                o.Property(e => e.Audience).HasDefaultValue(AnnouncementAudience.AdminOnly).ValueGeneratedNever();
                o.Property(e => e.Severity).HasDefaultValue(AnnouncementSeverity.Info).ValueGeneratedNever();
                o.Property(e => e.Source).HasDefaultValue(AnnouncementSource.Seeded).ValueGeneratedNever();
                // CreatedAtUtc deliberately KEEPS the generated-on-add behaviour the enums give up: unlike
                // an enum ordinal, default(DateTime) (0001-01-01) is never a legitimate value here, so
                // "unset falls back to now()" is a useful safety net rather than a silent data change.
                o.Property(e => e.CreatedAtUtc).HasDefaultValueSql("now()");
                // Slug is unique WHERE it is set. The filter is not strictly required (Postgres already
                // lets NULLs repeat in a unique index) but it states the intent: many admin rows carry no
                // slug, and exactly one row may carry any given slug.
                o.HasIndex(e => e.Slug).IsUnique().HasFilter("\"Slug\" IS NOT NULL");
                // The /active window predicate, in the order the query filters: publish-from is always
                // compared, expiry is the second term.
                o.HasIndex(e => new { e.PublishFromUtc, e.ExpiresUtc });
            });

            builder.Entity<AnnouncementDismissal>(o =>
            {
                // COMPOSITE pk — this is what makes POST /dismiss idempotent at the DB level instead of by
                // a check-then-insert race in the service.
                o.HasKey(e => new { e.AnnouncementId, e.UserId });
                // Deleting an announcement drops its dismissals; a dismissal of a row that no longer
                // exists carries no meaning. No FK to MyHubUser on purpose (see the DAO).
                o.HasOne<Announcement>()
                    .WithMany()
                    .HasForeignKey(e => e.AnnouncementId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
                // /active anti-joins on the caller's own dismissals.
                o.HasIndex(e => e.UserId);
            });

            builder.Entity<AnnouncementSeedLog>(o =>
            {
                // Slug IS the key: a concurrent double-seed during a rolling deploy loses at the DB rather
                // than inserting the announcement twice.
                o.HasKey(e => e.Slug);
            });

            builder.Entity<ProcessedStripeEvent>(o =>
            {
                // The event id IS the key: the unique constraint, not a SELECT-then-INSERT, is what stops two
                // concurrent deliveries of the same Stripe event from both processing it (KAN-103).
                o.HasKey(e => e.StripeEventId);
                o.Property(e => e.StripeEventId).HasMaxLength(255);
                o.Property(e => e.RawType).HasMaxLength(255);
                // Guards the stale-claim takeover: only one of two racing redeliveries can move it.
                o.Property(e => e.ClaimedUtc).IsConcurrencyToken();
            });

            // KAN-159 view de-duplication. The (VideoId, ViewerKey, ViewedAt) index serves the "seen in the last
            // 24 h?" probe; it also covers the VideoId FK, so EF adds no separate FK index. Cascade from the video
            // so deleting a film takes its view rows with it (the total lives on the deleted row anyway).
            builder.Entity<VideoView>(o =>
            {
                o.HasKey(e => e.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
                o.Property(e => e.ViewerKey).HasMaxLength(100).IsRequired();
                o.HasIndex(e => new { e.VideoId, e.ViewerKey, e.ViewedAt });
                o.HasOne<VideoMetadata>()
                    .WithMany()
                    .HasForeignKey(e => e.VideoId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // KAN-160 likes. The composite PK (UserId, VideoId) is the unique constraint behind the idempotent
            // PUT (INSERT ... ON CONFLICT DO NOTHING); EF adds an IX on VideoId for the cascade FK. No FK to
            // AspNetUsers on purpose (see the DAO).
            builder.Entity<VideoLike>(o =>
            {
                o.HasKey(e => new { e.UserId, e.VideoId });
                o.Property(e => e.UserId).HasMaxLength(450);
                o.HasOne<VideoMetadata>()
                    .WithMany()
                    .HasForeignKey(e => e.VideoId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // KAN-161 watchlist. Same shape as VideoLike: the composite PK (UserId, VideoId) is the unique
            // constraint behind the idempotent PUT; the cascade FK removes items of a deleted video (EF adds an
            // IX on VideoId for it). The per-user list is served by the PK's leading UserId column.
            builder.Entity<WatchlistItem>(o =>
            {
                o.HasKey(e => new { e.UserId, e.VideoId });
                o.Property(e => e.UserId).HasMaxLength(450);
                o.HasOne<VideoMetadata>()
                    .WithMany()
                    .HasForeignKey(e => e.VideoId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // KAN-162 watch progress. Same shape as WatchlistItem: the composite PK (UserId, VideoId) is the unique
            // constraint behind the upsert (INSERT ... ON CONFLICT DO UPDATE); the cascade FK removes rows of a
            // deleted video (EF adds an IX on VideoId for it). The per-user list is served by the PK's leading
            // UserId column.
            builder.Entity<WatchProgress>(o =>
            {
                o.ToTable("WatchProgress");
                o.HasKey(e => new { e.UserId, e.VideoId });
                o.Property(e => e.UserId).HasMaxLength(450);
                o.HasOne<VideoMetadata>()
                    .WithMany()
                    .HasForeignKey(e => e.VideoId)
                    .IsRequired()
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<OAuthClient>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
            });

            builder.Entity<AuthorizationCode>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
            });

            builder.Entity<RefreshTokenDAO>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
                // Family revocation (reuse detection, logout) filters by FamilyId.
                o.HasIndex(c => c.FamilyId);
                // Rotation revokes the presented token with UPDATE ... WHERE "Id" = @id AND "IsRevoked" = @old:
                // of two concurrent refreshes of one token exactly one affects the row; the other gets
                // DbUpdateConcurrencyException and is treated as reuse. Model-only, no column change.
                o.Property(c => c.IsRevoked).IsConcurrencyToken();
            });

            builder.Entity<AllowedScope>(o =>
            {
                o.HasKey(o => o.Id);
                o.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");

                o.HasOne(a => a.OAuthClient)
                    .WithMany(a => a.AllowedScopes)
                    .HasForeignKey(a => a.OAuthClientId);
            });
        }
    }
}
