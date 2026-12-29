// Shared sign-in for the local e2e scripts: the OAuth2 PKCE chain the SPA runs.
//   1. unauthenticated GET /auth/authorize -> 302 to the SPA login with an opaque login_challenge
//   2. POST /account/login (JSON, Origin + X-CSRF: 1) with that challenge -> Identity cookie + `next`
//   3. GET next (the rebuilt /auth/authorize URL) -> 302 to the redirect_uri with the authorization code
// All requests share the browser context's cookie jar; redirects are read, not followed (the redirect_uri has no handler).

// Origin sent with the login and the token exchange: must be in the API's CSRF allowlist (ClientUrl; Development also allows this default).
const ORIGIN = process.env.SPA_ORIGIN || "https://localhost:44495";

/** What the SPA sends with every write; the API answers 403 csrf_failed without it. */
export const SPA_HEADERS = { Origin: ORIGIN, "X-CSRF": "1" };

/** Returns { code, where }; code is null when a step failed. `check(name, ok, detail)` is called for each step. */
export async function loginAndAuthorize({ context, api, authUrl, email, password, check = () => {} }) {
  const first = await context.request.get(authUrl, { maxRedirects: 0 });
  const firstLoc = first.headers()["location"];
  const loginChallenge = firstLoc ? new URL(firstLoc, api).searchParams.get("login_challenge") : null;
  if (first.status() !== 302 || !loginChallenge)
    throw new Error(`unauthenticated /auth/authorize -> ${first.status()} (expected a 302 to the SPA login with a login_challenge)`);

  const login = await context.request.post(`${api}/account/login`, {
    headers: { ...SPA_HEADERS, "Content-Type": "application/json", Accept: "application/json" },
    data: JSON.stringify({ email, password, rememberMe: false, loginChallenge }),
  });
  const body = await login.json().catch(() => ({}));
  const signedIn = login.status() === 200 && body.status === "signed_in";
  check("account-login", signedIn,
    `POST /account/login -> ${login.status()} status=${body.status ?? body.code ?? "<none>"} (expect 200 signed_in)`);
  if (!signedIn) return { code: null, where: "/account/login" };

  const nextOk = typeof body.next === "string" && new URL(body.next).pathname === "/auth/authorize";
  check("login-challenge-next", nextOk, `next=${body.next ? "<authorize URL>" : "<missing>"} (expect the rebuilt /auth/authorize URL)`);
  if (!nextOk) return { code: null, where: "/account/login" };

  const authorize = await context.request.get(body.next, { maxRedirects: 0 });
  const loc = authorize.headers()["location"];
  const landed = loc ? new URL(loc, api) : null;
  return { code: landed?.searchParams.get("code") ?? null, where: landed ? landed.pathname : `HTTP ${authorize.status()}` };
}
