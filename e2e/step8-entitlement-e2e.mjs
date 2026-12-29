// Step 8 verification (REAL Postgres): a non-subscriber BUYER with a per-video entitlement can play
// the OWNED video (via the case-insensitive HasVideoEntitlement / resolver on real Npgsql, using the
// real UPPER-cased JWT nameid — the fix #4 scenario) but is 403 on an UNOWNED video; and the
// owned-content endpoint lists the entitlement. Uses the seeded fixture (buyer + entitlement).
//
// Run: JWT_SECRET=<same as API> node step8-entitlement-e2e.mjs
import { chromium } from "playwright";
import crypto from "crypto";
import { loginAndAuthorize, SPA_HEADERS } from "./login.mjs";

const API = process.env.API_BASE || "https://localhost:7034";
const CLIENT_ID = (process.env.CLIENT_ID || "69DCAEA4-BCE1-ED11-AFDD-00155D57C190").toLowerCase();
const REDIRECT = process.env.REDIRECT_URI || "https://localhost:7034/e2e-callback";
const EMAIL = process.env.BUYER_EMAIL || "buyer.e2e@myhub.local";
const PASS = process.env.BUYER_PASS || process.env.ADMIN_PASSWORD;
if (!PASS) throw new Error("Set ADMIN_PASSWORD to the API's admin seed password (fixture users share its hash).");
const OWNED = "a1b2c3d4-0000-0000-0000-0000000000a1";
const UNOWNED = "a1b2c3d4-0000-0000-0000-0000000000a2";

const b64url = (buf) => Buffer.from(buf).toString("base64").replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
const verifier = b64url(crypto.randomBytes(32));
const challenge = b64url(crypto.createHash("sha256").update(verifier).digest());
const results = [];
const check = (name, ok, detail) => { results.push({ name, ok }); console.log(`[${ok ? "PASS" : "FAIL"}] ${name}: ${detail}`); };
const decodeJwt = (t) => { try { return JSON.parse(Buffer.from(t.split(".")[1].replace(/-/g, "+").replace(/_/g, "/"), "base64").toString()); } catch { return {}; } };

const browser = await chromium.launch({ headless: true });
const context = await browser.newContext({ ignoreHTTPSErrors: true });
try {
  // Login (buyer) -> code -> token (stac).
  const authUrl = `${API}/auth/authorize?client_id=${CLIENT_ID}&redirect_uri=${encodeURIComponent(REDIRECT)}` +
    `&response_type=code&state=e2e&code_challenge=${challenge}&code_challenge_method=S256`;
  const { code, where } = await loginAndAuthorize({ context, api: API, authUrl, email: EMAIL, password: PASS });
  check("buyer-login", !!code, code ? "authorization code captured" : `no code (landed ${where})`);
  if (!code) throw new Error("login failed");

  const tok = await context.request.post(`${API}/auth/token`, {
    headers: SPA_HEADERS,
    form: { grant_type: "authorization_code", code, redirect_uri: REDIRECT, client_id: CLIENT_ID, code_verifier: verifier },
  });
  const accessToken = (await tok.json()).access_token;
  const claims = decodeJwt(accessToken);
  const roleKey = Object.keys(claims).find((k) => k.endsWith("/role") || k === "role");
  const nameidKey = Object.keys(claims).find((k) => k.endsWith("/nameidentifier") || k === "nameid");
  check("buyer-is-nonsubscriber", (roleKey && claims[roleKey] === "nonsubscriber"),
    `JWT role='${roleKey ? claims[roleKey] : "?"}' (must be nonsubscriber — access must come from the entitlement, not a subscription)`);
  console.log(`  JWT nameid='${nameidKey ? claims[nameidKey] : "?"}' (note the UPPER case vs lowercase stored Entitlement.UserId)`);

  // Owned video -> 200 (entitlement via real Npgsql HasVideoEntitlement, case-insensitive userId).
  const owned = await context.request.get(`${API}/Playback/${OWNED}`);
  check("owned-video-plays", owned.status() === 200, `/Playback(owned) -> ${owned.status()} (expect 200 via entitlement)`);

  // Unowned video -> 403 (non-subscriber, no entitlement).
  const unowned = await context.request.get(`${API}/Playback/${UNOWNED}`);
  check("unowned-video-blocked", unowned.status() === 403, `/Playback(unowned) -> ${unowned.status()} (expect 403)`);

  // Owned-content endpoint lists the entitlement.
  const mine = await context.request.get(`${API}/Entitlements/mine`);
  const list = mine.ok() ? await mine.json() : [];
  const hasOwned = Array.isArray(list) && list.some((e) => String(e.targetId).toLowerCase() === OWNED);
  check("owned-content-lists-entitlement", hasOwned, `/Entitlements/mine -> ${mine.status()}, ${Array.isArray(list) ? list.length : 0} item(s), contains owned=${hasOwned}`);

  const pass = results.every((r) => r.ok);
  console.log(`\n${results.filter((r) => r.ok).length}/${results.length} -> ${pass ? "STEP8_ENTITLEMENT_OK" : "STEP8_ENTITLEMENT_FAILED"}`);
  await browser.close();
  process.exit(pass ? 0 : 1);
} catch (e) {
  console.error("STEP8_E2E_ERROR", e);
  await browser.close();
  process.exit(1);
}
