// Step 1 verification — auth-scheme unification (cookie -> stac JWT) for /Playback.
// Proves, via the REAL OAuth2 PKCE browser flow, that an existing SUBSCRIBER (role derived from an
// open subscription window, NOT admin) is authorized by the unified JWT scheme on /Playback (which
// returns the signed content URL — the old /SAS endpoint no longer exists),
// and that a stale/expired stac is correctly rejected (401) by the stricter JwtBearer validation.
//
// Real HLS byte-streaming is intentionally OUT OF SCOPE here: it is downstream of authorization and
// unaffected by the scheme swap (and blocked locally by the media-worker's localhost CORS). We assert
// /Playback returns 200 with a signed URL, which is the auth outcome the scheme change actually risks.
//
// Prereqs: API running on https://localhost:7034 (Development) with JWTSecretKey set to $JWT_SECRET;
// local-fixture.sql applied (OAuth client + subscriber + premium video).
//
// Run: JWT_SECRET=<same as API> node step1-auth-e2e.mjs
import { chromium } from "playwright";
import crypto from "crypto";
import { loginAndAuthorize, SPA_HEADERS } from "./login.mjs";

const API = process.env.API_BASE || "https://localhost:7034";
// Config ClientId (uppercase) == JWT audience (JwtGenerator upper-cases it). The authorize/token
// client lookup is case-sensitive against the lowercase-stored uuid, so use lowercase for the OAuth
// requests; the issued token's audience is still uppercased and matches ValidAudience.
const JWT_AUD = process.env.CLIENT_ID || "69DCAEA4-BCE1-ED11-AFDD-00155D57C190";
const CLIENT_ID = JWT_AUD.toLowerCase();
const REDIRECT = process.env.REDIRECT_URI || "https://localhost:7034/e2e-callback";
const EMAIL = process.env.SUB_EMAIL || "subscriber.e2e@myhub.local";
const PASS = process.env.SUB_PASS || process.env.ADMIN_PASSWORD;
if (!PASS) throw new Error("Set ADMIN_PASSWORD to the API's admin seed password (fixture users share its hash).");
const VIDEO_ID = process.env.VIDEO_ID || "a1b2c3d4-0000-0000-0000-0000000000a1";
const JWT_SECRET = process.env.JWT_SECRET;
if (!JWT_SECRET) { console.error("JWT_SECRET env required (must match the API's JWTSecretKey)"); process.exit(2); }

const b64url = (buf) => Buffer.from(buf).toString("base64").replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
const verifier = b64url(crypto.randomBytes(32));
const challenge = b64url(crypto.createHash("sha256").update(verifier).digest());

const results = [];
const check = (name, ok, detail) => { results.push({ name, ok, detail }); console.log(`[${ok ? "PASS" : "FAIL"}] ${name}: ${detail}`); };
const decodeJwt = (t) => { try { return JSON.parse(Buffer.from(t.split(".")[1].replace(/-/g, "+").replace(/_/g, "/"), "base64").toString()); } catch { return {}; } };
function signHs256(payload, secret) {
  const seg = b64url(JSON.stringify({ alg: "HS256", typ: "JWT" })) + "." + b64url(JSON.stringify(payload));
  return seg + "." + b64url(crypto.createHmac("sha256", secret).update(seg).digest());
}

const browser = await chromium.launch({ headless: true });
const context = await browser.newContext({ ignoreHTTPSErrors: true });
const authUrl = `${API}/auth/authorize?client_id=${CLIENT_ID}&redirect_uri=${encodeURIComponent(REDIRECT)}` +
  `&response_type=code&state=e2e&code_challenge=${challenge}&code_challenge_method=S256`;

try {
  // 1+2. Real IdP login -> Identity application cookie; then OAuth2 PKCE authorize -> authorization code.
  const { code, where } = await loginAndAuthorize({ context, api: API, authUrl, email: EMAIL, password: PASS, check });
  check("authorize-code", !!code, code ? `code captured at ${where}` : `no code; landed on ${where} (login likely failed)`);
  if (!code) throw new Error("no authorization code");

  // 3. Token exchange -> access_token + sets the `stac` cookie in the context.
  const tok = await context.request.post(`${API}/auth/token`, {
    headers: SPA_HEADERS,
    form: { grant_type: "authorization_code", code, redirect_uri: REDIRECT, client_id: CLIENT_ID, code_verifier: verifier },
  });
  const tokJson = tok.ok() ? await tok.json() : {};
  const accessToken = tokJson.access_token;
  check("token+stac", !!accessToken, accessToken ? `access_token issued (HTTP ${tok.status()})` : `token failed HTTP ${tok.status()}`);
  if (!accessToken) throw new Error("no access_token");
  const claims = decodeJwt(accessToken);
  const roleKey = Object.keys(claims).find((k) => k.endsWith("/role") || k === "role");
  const role = roleKey ? claims[roleKey] : undefined;
  check("role-is-subscriber", role === "subscriber", `JWT role='${role}' (must be 'subscriber' — proves the sub-window path, not admin)`);

  // 4. /Playback under the unified JWT scheme (stac cookie auto-read by JwtBearer.OnMessageReceived).
  const pb = await context.request.get(`${API}/Playback/${VIDEO_ID}`);
  check("playback-authorized", pb.status() === 200, `/Playback/{id} -> ${pb.status()} (expect 200 for a valid subscriber under JWT)`);

  // 5. The signed content URL. The old /SAS/film endpoint is gone; /Playback is now the only path that
  //    hands an authorized caller a signed content URL (media-Worker token), so assert its payload: a
  //    non-empty url for this video's master playlist, valid into the future.
  const pbBody = pb.ok() ? await pb.json().catch(() => ({})) : {};
  const expiresAt = Date.parse(pbBody.expiresAt);
  const signedOk = typeof pbBody.url === "string" && pbBody.url.includes("master.m3u8") && pbBody.url.includes("token=") && expiresAt > Date.now();
  check("playback-signed-url", signedOk,
    `/Playback body url=${pbBody.url ? "<present>" : "<missing>"}, expiresAt=${pbBody.expiresAt} (expect a signed master.m3u8 URL valid in the future)`);

  // 6. Stale/expired stac must be REJECTED by the stricter JwtBearer lifetime validation (401).
  //    Sent as the `stac` COOKIE, the way the SPA does: /Playback is AllowAnonymous and only answers
  //    401 (vs 403) when a stac cookie is present but fails to authenticate (PlaybackController). Fresh
  //    context so no valid cookie leaks in. Token is otherwise valid (iss/aud/signature) so the failure
  //    is specifically the expiry.
  const now = Math.floor(Date.now() / 1000);
  const expired = signHs256({
    nameid: "a1b2c3d4-0000-0000-0000-000000000001",
    client_id: JWT_AUD, role: "subscriber",
    iss: API, aud: JWT_AUD, nbf: now - 7200, iat: now - 7200, exp: now - 3600,
  }, JWT_SECRET);
  const fresh = await browser.newContext({ ignoreHTTPSErrors: true });
  const expResp = await fresh.request.get(`${API}/Playback/${VIDEO_ID}`, { headers: { Cookie: `stac=${expired}` } });
  check("expired-stac-401", expResp.status() === 401, `expired stac -> ${expResp.status()} (expect 401 — proves ValidateLifetime rejects stale tokens)`);
  await fresh.close();

  const pass = results.every((r) => r.ok);
  console.log(`\n${results.filter((r) => r.ok).length}/${results.length} checks -> ${pass ? "STEP1_E2E_OK" : "STEP1_E2E_FAILED"}`);
  console.log("NOTE: real HLS byte-streaming is out of scope for this gate (downstream of auth; unaffected by the scheme swap).");
  await browser.close();
  process.exit(pass ? 0 : 1);
} catch (e) {
  console.error("STEP1_E2E_ERROR", e);
  await browser.close();
  process.exit(1);
}
