// Prints the SQL that seeds (or repairs) the E2E account with authenticator 2FA enabled (KAN-228).
// No dependencies, no database connection and no values in the repo: everything comes from the environment.
//
//   E2E_2FA_EMAIL           login of the account (its own address, never a real user's)
//   E2E_2FA_PASSWORD        >= 12 characters
//   E2E_2FA_TOTP_SECRET     base32 authenticator key, e.g. 32 characters (160 bits)
//   E2E_2FA_RECOVERY_CODES  comma- or whitespace-separated, stored exactly as given
//
//   node seed-2fa-user.mjs | docker exec -i <db-container> psql -v ON_ERROR_STOP=1 -U <user> -d <db>
//
// Re-running resets the account: password, TOTP secret, all recovery codes, lockout. STAGING/DEV ONLY.
import { pbkdf2Sync, randomBytes, randomUUID } from 'node:crypto';

const USER_ID = 'e2e2fa00-0000-4000-8000-000000000228';

function fail(message) {
  console.error(`seed-2fa-user: ${message}`);
  process.exit(1);
}

function required(name) {
  const value = process.env[name]?.trim();
  if (!value) fail(`${name} is not set`);
  return value;
}

// ASP.NET Core Identity password hash, format V3: 0x01 | PRF (2 = HMAC-SHA512) | iterations | salt length | salt | key.
function hashPassword(password) {
  const iterations = 100_000;
  const salt = randomBytes(16);
  const header = Buffer.alloc(13);
  header.writeUInt8(1, 0);
  header.writeUInt32BE(2, 1);
  header.writeUInt32BE(iterations, 5);
  header.writeUInt32BE(salt.length, 9);
  return Buffer.concat([header, salt, pbkdf2Sync(password, salt, iterations, 32, 'sha512')]).toString('base64');
}

// Validation messages name the variable and never echo its value.
const email = required('E2E_2FA_EMAIL');
if (!/^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$/.test(email)) fail('E2E_2FA_EMAIL is not a plain email address');
const password = required('E2E_2FA_PASSWORD');
if (password.length < 12) fail('E2E_2FA_PASSWORD needs at least 12 characters');
const totpSecret = required('E2E_2FA_TOTP_SECRET').toUpperCase();
if (!/^[A-Z2-7]{16,}$/.test(totpSecret)) fail('E2E_2FA_TOTP_SECRET must be at least 16 base32 characters (A-Z, 2-7), no padding');
const codes = required('E2E_2FA_RECOVERY_CODES').split(/[,\s]+/).filter(Boolean);
if (!codes.every((code) => /^[A-Za-z0-9-]{8,}$/.test(code))) {
  fail('every code in E2E_2FA_RECOVERY_CODES needs at least 8 characters: letters, digits, dashes');
}
if (new Set(codes).size !== codes.length) fail('E2E_2FA_RECOVERY_CODES contains duplicates');

if (process.stdout.isTTY) fail('the SQL contains the TOTP secret and recovery codes; pipe it into psql instead of the terminal');

const q = (value) => `'${value.replaceAll("'", "''")}'`;
const normalized = email.toUpperCase();

// Plain SQL (no psql meta-commands). Token names are the ones Identity's UserStore reads.
process.stdout.write(`BEGIN;
DO $$ BEGIN
  IF EXISTS (SELECT 1 FROM "AspNetUsers"
             WHERE ("NormalizedEmail" = ${q(normalized)} OR "NormalizedUserName" = ${q(normalized)}) AND "Id" <> ${q(USER_ID)}) THEN
    RAISE EXCEPTION 'E2E_2FA_EMAIL already belongs to another account; refusing to overwrite it';
  END IF;
  IF NOT EXISTS (SELECT 1 FROM "AspNetRoles" WHERE "Name" = 'nonsubscriber') THEN
    RAISE EXCEPTION 'role nonsubscriber is missing; start the API once before seeding';
  END IF;
END $$;
INSERT INTO "AspNetUsers" (
  "Id","StripeCustomerId","SubscriptionStartDateUTC","SubscriptionEndDateUTC",
  "UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PasswordHash",
  "SecurityStamp","ConcurrencyStamp","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount",
  "CreatedAtUtc","EmailConfirmedAtUtc")
VALUES (
  ${q(USER_ID)}, 'cus_e2e_2fa', now() - interval '100 days', now() - interval '70 days',
  ${q(email)}, ${q(normalized)}, ${q(email)}, ${q(normalized)}, true, ${q(hashPassword(password))},
  ${q(randomUUID())}, ${q(randomUUID())}, false, true, true, 0,
  now(), now())
ON CONFLICT ("Id") DO UPDATE SET
  "UserName" = EXCLUDED."UserName", "NormalizedUserName" = EXCLUDED."NormalizedUserName",
  "Email" = EXCLUDED."Email", "NormalizedEmail" = EXCLUDED."NormalizedEmail", "EmailConfirmed" = true,
  "PasswordHash" = EXCLUDED."PasswordHash", "SecurityStamp" = EXCLUDED."SecurityStamp",
  "ConcurrencyStamp" = EXCLUDED."ConcurrencyStamp", "TwoFactorEnabled" = true,
  "LockoutEnd" = NULL, "AccessFailedCount" = 0,
  "EmailConfirmedAtUtc" = COALESCE("AspNetUsers"."EmailConfirmedAtUtc", now());
INSERT INTO "AspNetUserRoles" ("UserId","RoleId")
SELECT ${q(USER_ID)}, "Id" FROM "AspNetRoles" WHERE "Name" = 'nonsubscriber'
ON CONFLICT DO NOTHING;
INSERT INTO "AspNetUserTokens" ("UserId","LoginProvider","Name","Value") VALUES
  (${q(USER_ID)}, '[AspNetUserStore]', 'AuthenticatorKey', ${q(totpSecret)}),
  (${q(USER_ID)}, '[AspNetUserStore]', 'RecoveryCodes', ${q(codes.join(';'))})
ON CONFLICT ("UserId","LoginProvider","Name") DO UPDATE SET "Value" = EXCLUDED."Value";
COMMIT;
`);
