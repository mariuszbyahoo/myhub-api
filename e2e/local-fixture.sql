-- Reusable LOCAL dev/E2E fixture for MyHub.VideoHosting.
-- Idempotent. Seeds against the local `CreativeCookies` Postgres AFTER the API has run once
-- (the app seeds roles admin/subscriber/nonsubscriber + the admin user admin@example.com
-- with password ADMIN_PASSWORD). Used by: Step-1 auth E2E, the one-time-purchase billing E2E, and the
-- entitlement tests.
--
-- Apply:
--   docker exec -i sfw-postgres psql -U postgres -d CreativeCookies < e2e/local-fixture.sql
--
-- Contents:
--   * OAuth client (Id == config ClientId) with a local capturable redirect_uri.
--   * A SUBSCRIBER user (open subscription window -> becomes role 'subscriber' at token issue),
--     login-able with ADMIN_PASSWORD (password hash copied from the seeded admin).
--   * A Premium, HLS-playable VideoMetadata row (so /Playback returns 200, not 404).

-- ── OAuth client ─────────────────────────────────────────────────────────────
-- Id must equal appsettings.Development.json ClientId so the JWT audience matches.
INSERT INTO "OAuthClients" ("Id", "ClientSecret", "RedirectUri")
VALUES ('69DCAEA4-BCE1-ED11-AFDD-00155D57C190', '', 'https://localhost:7034/e2e-callback')
ON CONFLICT ("Id") DO UPDATE SET "RedirectUri" = EXCLUDED."RedirectUri";

-- ── Subscriber user (ADMIN_PASSWORD, open subscription window) ──────────────
-- Copies PasswordHash from the seeded admin (same password ADMIN_PASSWORD; Identity hashes are
-- self-contained so the copied hash validates). No role rows: CheckSubscriptionStatus assigns
-- 'subscriber' at token issue from the date window below. EmailConfirmed=true (login requires it).
INSERT INTO "AspNetUsers" (
  "Id","StripeCustomerId","SubscriptionStartDateUTC","SubscriptionEndDateUTC","HangfireJobId",
  "UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PasswordHash",
  "SecurityStamp","ConcurrencyStamp","PhoneNumber","PhoneNumberConfirmed","TwoFactorEnabled",
  "LockoutEnd","LockoutEnabled","AccessFailedCount","CreatedAtUtc","EmailConfirmedAtUtc")
SELECT
  'a1b2c3d4-0000-0000-0000-000000000001', 'cus_e2e_subscriber',
  now() - interval '30 days', now() + interval '30 days', NULL,
  'subscriber.e2e@myhub.local','SUBSCRIBER.E2E@MYHUB.LOCAL',
  'subscriber.e2e@myhub.local','SUBSCRIBER.E2E@MYHUB.LOCAL',
  true, "PasswordHash",
  gen_random_uuid()::text, gen_random_uuid()::text, NULL, false, false,
  NULL, true, 0, now(), now()
FROM "AspNetUsers" WHERE "Email" = 'admin@example.com'
ON CONFLICT ("Id") DO UPDATE SET
  "SubscriptionStartDateUTC" = now() - interval '30 days',
  "SubscriptionEndDateUTC"   = now() + interval '30 days',
  "EmailConfirmed" = true,
  "EmailConfirmedAtUtc" = COALESCE("AspNetUsers"."EmailConfirmedAtUtc", now());

-- Give the subscriber an initial role so token issue has a non-null role to inspect. A registered
-- user always has one; CheckSubscriptionStatus then promotes 'nonsubscriber' -> 'subscriber' at
-- token issue because the subscription window above is open (the faithful subscriber path).
INSERT INTO "AspNetUserRoles" ("UserId","RoleId")
SELECT 'a1b2c3d4-0000-0000-0000-000000000001', r."Id" FROM "AspNetRoles" r WHERE r."Name" = 'nonsubscriber'
ON CONFLICT ("UserId","RoleId") DO NOTHING;

-- ── Premium, HLS-playable videos ─────────────────────────────────────────────
-- VideoFormat 0 = TwoD (R2 provider). HlsMasterPlaylistPath non-null so /Playback returns 200.
-- Video A1: the "owned" video (buyer has an entitlement). Video A2: an UNOWNED video (buyer 403s).
INSERT INTO "VideosMetadata"
  ("Id","Name","Description","Length","ThumbnailName","BlobUrl","CreatedOn","HlsMasterPlaylistPath","VideoFormat")
VALUES
  ('a1b2c3d4-0000-0000-0000-0000000000a1','E2E Premium Video (owned)','local fixture','00:00:05','thumb.jpg','',
   now(), 'videos/a1b2c3d4-0000-0000-0000-0000000000a1/master.m3u8', 0),
  ('a1b2c3d4-0000-0000-0000-0000000000a2','E2E Premium Video (unowned)','local fixture','00:00:05','thumb.jpg','',
   now(), 'videos/a1b2c3d4-0000-0000-0000-0000000000a2/master.m3u8', 0)
ON CONFLICT ("Id") DO NOTHING;

-- ── Non-subscriber BUYER with a per-video entitlement for video A1 ────────────
-- Closed subscription window (so access comes ONLY from the entitlement, not a subscription).
-- Login-able with ADMIN_PASSWORD (hash copied from the admin). Role nonsubscriber.
INSERT INTO "AspNetUsers" (
  "Id","StripeCustomerId","SubscriptionStartDateUTC","SubscriptionEndDateUTC","HangfireJobId",
  "UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PasswordHash",
  "SecurityStamp","ConcurrencyStamp","PhoneNumber","PhoneNumberConfirmed","TwoFactorEnabled",
  "LockoutEnd","LockoutEnabled","AccessFailedCount","CreatedAtUtc","EmailConfirmedAtUtc")
SELECT
  'a1b2c3d4-0000-0000-0000-000000000002', 'cus_e2e_buyer',
  now() - interval '100 days', now() - interval '70 days', NULL,
  'buyer.e2e@myhub.local','BUYER.E2E@MYHUB.LOCAL',
  'buyer.e2e@myhub.local','BUYER.E2E@MYHUB.LOCAL',
  true, "PasswordHash",
  gen_random_uuid()::text, gen_random_uuid()::text, NULL, false, false,
  NULL, true, 0, now(), now()
FROM "AspNetUsers" WHERE "Email" = 'admin@example.com'
ON CONFLICT ("Id") DO UPDATE SET
  "SubscriptionStartDateUTC" = now() - interval '100 days',
  "SubscriptionEndDateUTC"   = now() - interval '70 days',
  "EmailConfirmed" = true,
  "EmailConfirmedAtUtc" = COALESCE("AspNetUsers"."EmailConfirmedAtUtc", now());

INSERT INTO "AspNetUserRoles" ("UserId","RoleId")
SELECT 'a1b2c3d4-0000-0000-0000-000000000002', r."Id" FROM "AspNetRoles" r WHERE r."Name" = 'nonsubscriber'
ON CONFLICT ("UserId","RoleId") DO NOTHING;

-- The entitlement. UserId stored LOWERCASE (as the webhook writes it); the resolver receives the
-- UPPER-cased JWT nameid — exercises the case-insensitive HasVideoEntitlement (fix #4) on real Npgsql.
-- AccessFromUtc = now(): an IMMEDIATE entitlement. Since KAN-27 the cooling-off policy fails CLOSED on a
-- NULL AccessFromUtc (access needs AccessFromUtc <= now), so leaving it NULL makes the owned video 403.
-- The upsert also repairs a row seeded by an older version of this fixture.
INSERT INTO "Entitlements" ("Id","UserId","TargetType","TargetId","StripePriceId","PaymentReference","GrantedAtUtc","AccessFromUtc")
VALUES ('e0000000-0000-0000-0000-000000000001','a1b2c3d4-0000-0000-0000-000000000002',
        0, 'a1b2c3d4-0000-0000-0000-0000000000a1', 'price_e2e_fixture', 'pi_e2e_fixture', now(), now())
ON CONFLICT ("Id") DO UPDATE SET "AccessFromUtc" = COALESCE("Entitlements"."AccessFromUtc", EXCLUDED."AccessFromUtc");
