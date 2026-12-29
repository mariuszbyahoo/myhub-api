// Verifies endpoint 1 end-to-end against REAL Stripe: the buyer logs in and starts a one-time
// content checkout; prints the created Stripe Checkout Session id so its line item can be inspected
// (should be the ContentPrice's price id — the thread the webhook resolves).
import { chromium } from "playwright";
import crypto from "crypto";
import { loginAndAuthorize, SPA_HEADERS } from "./login.mjs";
import { readFileSync } from "fs";
import { resolve, dirname } from "path";
import { fileURLToPath } from "url";

const API = "https://localhost:7034";
const CLIENT_ID = "69dcaea4-bce1-ed11-afdd-00155d57c190";
const REDIRECT = "https://localhost:7034/e2e-callback";
const EMAIL = "buyer.e2e@myhub.local";
const PASS = process.env.BUYER_PASS || process.env.ADMIN_PASSWORD;
if (!PASS) throw new Error("Set ADMIN_PASSWORD to the API's admin seed password (fixture users share its hash).");
const scratch = process.env.SCRATCH || "";
const PRICE_ID = readFileSync(resolve(scratch, "onetime_price.txt"), "utf8").trim();

const b64url = (b) => Buffer.from(b).toString("base64").replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
const verifier = b64url(crypto.randomBytes(32));
const challenge = b64url(crypto.createHash("sha256").update(verifier).digest());

const browser = await chromium.launch({ headless: true });
const context = await browser.newContext({ ignoreHTTPSErrors: true });
try {
  const authUrl = `${API}/auth/authorize?client_id=${CLIENT_ID}&redirect_uri=${encodeURIComponent(REDIRECT)}&response_type=code&state=e2e&code_challenge=${challenge}&code_challenge_method=S256`;
  const { code } = await loginAndAuthorize({ context, api: API, authUrl, email: EMAIL, password: PASS });
  if (!code) throw new Error("login failed");
  await context.request.post(`${API}/auth/token`, { headers: SPA_HEADERS, form: { grant_type: "authorization_code", code, redirect_uri: REDIRECT, client_id: CLIENT_ID, code_verifier: verifier } });

  const res = await context.request.post(`${API}/StripeCheckout/CreateContentSession`, {
    data: { priceId: PRICE_ID },
    headers: { ...SPA_HEADERS, "content-type": "application/json" },
  });
  const status = res.status();
  const body = status === 200 ? await res.json() : await res.text();
  const url = typeof body === "object" ? body.destinationUrl : "";
  const sessionId = url ? (url.match(/cs_[a-zA-Z0-9_]+/) || [""])[0] : "";
  console.log(`CREATECONTENTSESSION_STATUS=${status}`);
  console.log(`CHECKOUT_URL_HOST=${url ? new URL(url).host : "-"}`);
  console.log(`STRIPE_SESSION_ID=${sessionId}`);
  await browser.close();
  process.exit(status === 200 && sessionId ? 0 : 1);
} catch (e) {
  console.error("CHECKOUT_CHECK_ERROR", e);
  await browser.close();
  process.exit(1);
}
