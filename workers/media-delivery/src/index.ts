/**
 * media-delivery — Cloudflare Worker that fronts the PRIVATE Cloudflare R2 bucket and streams
 * transcoded 2D HLS (master + variant playlists + .ts segments) only to viewers holding a valid
 * short-lived token issued by the MyHub API after a subscription check.
 *
 * SHARED-SECRET CONTRACT (must match MyHub.VideoHosting.Infrastructure.Storage.R2PlaybackUrlProvider):
 *   token = base64url( HMAC_SHA256( MEDIA_SIGNING_SECRET, "{id}:{exp}" ) )
 *     {id}  = the path segment after "videos/" (authorizes every object under videos/{id}/)
 *     {exp} = expiry as unix seconds
 *   Request URL: https://<media-host>/videos/{id}/<object>?token={token}&exp={exp}
 * The player appends the same token+exp to every sub-request. The Worker recomputes the HMAC
 * from the {id} in the request path and rejects mismatched or expired tokens.
 *
 * Bindings / vars (wrangler.toml):
 *   MEDIA_BUCKET          R2 bucket binding (private)
 *   MEDIA_SIGNING_SECRET  secret (wrangler secret put MEDIA_SIGNING_SECRET) — same value as the API
 *   ALLOWED_ORIGIN        CORS allow-origin (e.g. https://myhub.com.pl). If UNSET, the Worker sends NO
 *                         CORS headers at all (fail closed — never a "*" wildcard) and logs a warning.
 *   MAX_TTL_SECONDS       upper bound on how far in the future a token's exp may lie (default 14400 =
 *                         the API's default R2:PlaybackTokenTtlMinutes of 240 min). A token whose exp is
 *                         beyond now + MAX_TTL_SECONDS (+ a small clock-skew allowance) is rejected with
 *                         403 even if its HMAC is valid, so a URL minted with an abnormally long TTL
 *                         (bug, misconfig, leaked secret) cannot stay valid indefinitely.
 */

export interface Env {
  MEDIA_BUCKET: R2Bucket;
  MEDIA_SIGNING_SECRET: string;
  ALLOWED_ORIGIN?: string;
  MAX_TTL_SECONDS?: string;
}

// Default max token lifetime: matches the API's default PlaybackTokenTtlMinutes (240 min) — see
// MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs + R2PlaybackUrlProvider.cs.
const DEFAULT_MAX_TTL_SECONDS = 240 * 60;
// The API mints exp = API-now + TTL; if the edge clock lags the API clock slightly, a freshly minted
// token would look "too far in the future". Allow a small, fixed skew so valid URLs are not 403'd.
const CLOCK_SKEW_SECONDS = 300;

const enc = new TextEncoder();
let warnedNoOrigin = false;

function maxTtlSeconds(env: Env): number {
  const n = Number(env.MAX_TTL_SECONDS);
  return env.MAX_TTL_SECONDS && Number.isFinite(n) && n > 0 ? n : DEFAULT_MAX_TTL_SECONDS;
}

function corsHeaders(env: Env): Record<string, string> {
  if (!env.ALLOWED_ORIGIN) {
    // Fail closed: no wildcard. Browsers will block cross-origin reads until ALLOWED_ORIGIN is set.
    // Warn once per isolate (not per request) so a misconfig is visible in `wrangler tail` without flooding it.
    if (warnedNoOrigin) return {};
    warnedNoOrigin = true;
    console.warn("media-delivery: ALLOWED_ORIGIN is not set — sending no CORS headers (cross-origin playback will be blocked).");
    return {};
  }
  return {
    "Access-Control-Allow-Origin": env.ALLOWED_ORIGIN,
    "Access-Control-Allow-Methods": "GET,HEAD,OPTIONS",
    "Access-Control-Allow-Headers": "Range",
    "Access-Control-Expose-Headers": "Content-Length,Content-Range,Accept-Ranges",
  };
}

export default {
  async fetch(request: Request, env: Env, ctx: ExecutionContext): Promise<Response> {
    const cors = corsHeaders(env);

    if (request.method === "OPTIONS") return new Response(null, { status: 204, headers: cors });
    if (request.method !== "GET" && request.method !== "HEAD")
      return new Response("Method Not Allowed", { status: 405, headers: cors });

    const url = new URL(request.url);
    const key = url.pathname.replace(/^\/+/, ""); // e.g. "videos/{id}/master.m3u8"

    const parts = key.split("/");

    // ── PUBLIC thumbnails (UNGATED) ──────────────────────────────────────────────
    // Library posters must be readable by anonymous visitors, so thumbnails are served WITHOUT a
    // token. This branch is deliberately narrow so it can NEVER reach a token-gated videos/ object:
    //   • exactly TWO path segments, and the first is the literal "thumbnails"
    //   • the second is strictly {guid}.{jpg|jpeg|png|webp} — no slashes, no dots beyond the
    //     extension, no "..", no other prefix
    //   • the R2 key is REBUILT from the validated match (never the raw path)
    // (url.pathname is already %-decoded and dot-segment-normalized by the URL parser, so ".."
    //  cannot survive to here; the regex is a second, explicit guard.)
    if (parts[0] === "thumbnails") {
      if (parts.length !== 2) return new Response("Not Found", { status: 404, headers: cors });
      const m = /^([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\.(jpg|jpeg|png|webp)$/.exec(parts[1]);
      if (!m) return new Response("Not Found", { status: 404, headers: cors });

      // EDGE CACHE (Cloudflare Cache API) — thumbnails only. They're public and carry NO token/query, so
      // the URL is a STABLE cache key. On a HIT we serve from the nearest edge (no APAC R2 origin pull);
      // on a MISS we fetch from R2, build the response, and populate the cache in the background. This
      // never touches the token-gated videos/ path below (a per-request token would make caching unsafe
      // there — that's why only this ungated branch caches).
      const cache = caches.default;
      // Normalize the cache key to a GET on the URL so HEAD and GET SHARE one entry (the Cache API keys by
      // method): a HEAD populates/hits the same object a GET does — so `curl -sI` shows MISS then HIT.
      const cacheKey = new Request(url.toString(), { method: "GET" });
      const hit = await cache.match(cacheKey);
      if (hit) {
        // The manual Cache API does NOT emit cf-cache-status (that's Cloudflare's managed cache), so an
        // explicit x-cache header makes HIT/MISS observable via curl. HEAD gets headers only.
        const h = new Headers(hit.headers);
        h.set("x-cache", "HIT");
        return new Response(request.method === "HEAD" ? null : hit.body, { status: hit.status, headers: h });
      }

      const thumbKey = `thumbnails/${m[1]}.${m[2].toLowerCase()}`;
      const thumb = await env.MEDIA_BUCKET.get(thumbKey);
      if (!thumb) return new Response("Not Found", { status: 404, headers: cors });
      const th = new Headers(cors);
      thumb.writeHttpMetadata(th);
      th.set("etag", thumb.httpEtag);
      if (!th.has("Content-Type")) th.set("Content-Type", thumbContentType(m[2]));
      // Posters are NOT secret and are shown to anonymous users — safe to cache publicly (unlike the
      // token-gated video objects below, which are deliberately `private`). MODERATE browser TTL
      // (max-age=300) so an admin REPLACING a poster (thumbnails/{id}.jpg is a stable key, overwritten in
      // place) is visible within ~5 min; LONG edge/shared TTL (s-maxage=604800 = 7 days) so the Cache API
      // keeps the object hot at the edge; stale-while-revalidate keeps refresh cheap (background 304).
      // This is a staleness problem only — thumbnails are safe to cache — distinct from the .m3u8 no-store
      // (those embed a token and must never be shared-cached).
      th.set("Cache-Control", "public, max-age=300, s-maxage=604800, stale-while-revalidate=86400");

      // Populate the edge cache with the FULL object (under the GET-normalized key) even on a HEAD, so a
      // later GET hits. th carries no x-cache, so the cached copy is unmarked.
      const cached = new Response(thumb.body, { status: 200, headers: th });
      ctx.waitUntil(cache.put(cacheKey, cached.clone()));
      const live = new Headers(th);
      live.set("x-cache", "MISS");
      return new Response(request.method === "HEAD" ? null : cached.body, { status: 200, headers: live });
    }

    // ── PRIVATE HLS (token-gated) — only objects under videos/{id}/... ────────────
    if (parts.length < 3 || parts[0] !== "videos")
      return new Response("Not Found", { status: 404, headers: cors });
    const id = parts[1];

    const token = url.searchParams.get("token") || "";
    const exp = url.searchParams.get("exp") || "";
    const authz = await verify(id, exp, token, env.MEDIA_SIGNING_SECRET, maxTtlSeconds(env));
    if (!authz) return new Response("Forbidden", { status: 403, headers: cors });

    // ── Playlists (.m3u8): rewrite so every child URI carries the SAME token+exp ──────────────────
    // Browsers / hls.js do NOT reliably propagate the query string to playlist/segment sub-requests
    // (the playlist loader differs from the fragment loader, plus version/Range quirks), so a child
    // would go out bare and get 403'd. We rewrite the playlist body server-side — but ONLY after
    // verify() has passed above, and we mint NOTHING: the same token+exp are appended verbatim to
    // each relative URI. A tokenless request is still rejected (403) before reaching here, so a
    // caller who cannot present a valid token never learns a tokenised child URI — nothing leaks.
    if (key.endsWith(".m3u8")) {
      // Fetch the whole (tiny) playlist — NO Range: rewriting changes the body length, so a 206 with
      // the original byte offsets/Content-Range would be wrong. Playlists are a few hundred bytes, so
      // a full 200 is correct and simpler (browsers issue Range on segments, never on playlists).
      const pl = await env.MEDIA_BUCKET.get(key);
      if (!pl) return new Response("Not Found", { status: 404, headers: cors });
      const rewritten = rewritePlaylist(await pl.text(), token, exp);
      const ph = new Headers(cors);
      ph.set("Content-Type", "application/vnd.apple.mpegurl");
      // no-store, NOT private+max-age: the rewritten body EMBEDS the token, so any shared cache that
      // keyed it without the query string would serve user A's tokenised playlist to user B. Worker
      // responses aren't edge-cached by default, but no-store removes the leak vector unconditionally
      // and costs nothing (a few hundred bytes, fetched once per playback — 10s of caching buys nothing).
      ph.set("Cache-Control", "no-store");
      // Deliberately DO NOT carry over the object's etag / Content-Length: the body changed, so the
      // original validators would be wrong. The runtime sets Content-Length from the returned body.
      return new Response(request.method === "HEAD" ? null : rewritten, { status: 200, headers: ph });
    }

    // ── Segments (.ts) and any other object: original bytes, with Range support ───────────────────
    const rangeHeader = request.headers.get("Range");
    const range = parseRange(rangeHeader);
    const obj = await env.MEDIA_BUCKET.get(key, range ? { range } : undefined);
    if (!obj) return new Response("Not Found", { status: 404, headers: cors });

    const headers = new Headers(cors);
    obj.writeHttpMetadata(headers);
    headers.set("etag", obj.httpEtag);
    headers.set("Accept-Ranges", "bytes");
    if (!headers.has("Content-Type")) headers.set("Content-Type", contentTypeFor(key));
    // HLS .ts segments are immutable once transcoded, so cache them for a long time in the
    // viewer's browser (no re-download on seek/replay within a session). Kept `private` deliberately:
    // the URL's token+exp IS the authorization, so a shared/edge cache entry could outlive `exp` and
    // leak access — only the already-authorized browser caches these.
    headers.set("Cache-Control", cacheControlFor(key));

    if (range && obj.range && "offset" in obj.range && typeof obj.size === "number") {
      const r = obj.range as { offset: number; length?: number };
      const start = r.offset ?? 0;
      const length = r.length ?? obj.size - start;
      headers.set("Content-Range", `bytes ${start}-${start + length - 1}/${obj.size}`);
      return new Response(request.method === "HEAD" ? null : obj.body, { status: 206, headers });
    }
    return new Response(request.method === "HEAD" ? null : obj.body, { status: 200, headers });
  },
};

// Append the SAME ?token=&exp= to every RELATIVE URI in an HLS playlist so the browser carries the
// authorization to variant playlists and media segments. Rewrites bare resource lines AND URI="..."
// attributes (#EXT-X-MAP / #EXT-X-KEY / #EXT-X-MEDIA). Absolute URLs, data: URIs, and URIs that
// already carry a token are left untouched. token/exp are propagated verbatim (already URL-safe:
// base64url token, numeric exp) — the Worker never mints or re-signs.
function rewritePlaylist(body: string, token: string, exp: string): string {
  const qs = `token=${token}&exp=${exp}`;
  const append = (uri: string): string => {
    const u = uri.trim();
    // Skip absolute URLs (scheme://), protocol-relative URLs (//host/path), and data: URIs — only
    // path-relative URIs (which resolve under videos/{id}/ and hit this Worker) need the token.
    if (u === "" || /^[a-z][a-z0-9+.-]*:\/\//i.test(u) || u.startsWith("//") || u.startsWith("data:")) return uri;
    if (/[?&]token=/.test(u)) return uri;
    return u + (u.includes("?") ? "&" : "?") + qs;
  };
  return body
    .split("\n")
    .map((line) => {
      const t = line.replace(/[\r\n]+$/, "");
      if (t === "") return line;
      if (t.startsWith("#")) {
        // Tag line: only rewrite an embedded URI="..." (media/map/key); leave everything else.
        return t.replace(/URI="([^"]*)"/g, (_m, uri) => `URI="${append(uri)}"`);
      }
      // Resource line: a relative URI to a variant playlist or a media segment.
      return append(t);
    })
    .join("\n");
}

async function verify(id: string, exp: string, token: string, secret: string, maxTtl: number): Promise<boolean> {
  if (!id || !exp || !token || !secret) return false;
  const expNum = Number(exp);
  const nowSec = Date.now() / 1000;
  if (!Number.isFinite(expNum) || expNum < nowSec) return false; // expired
  if (expNum > nowSec + maxTtl + CLOCK_SKEW_SECONDS) return false; // lifetime beyond the allowed max
  const expected = await hmacBase64Url(`${id}:${exp}`, secret);
  return timingSafeEqual(expected, token);
}

async function hmacBase64Url(message: string, secret: string): Promise<string> {
  const key = await crypto.subtle.importKey("raw", enc.encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = await crypto.subtle.sign("HMAC", key, enc.encode(message));
  return base64Url(new Uint8Array(sig));
}

function base64Url(bytes: Uint8Array): string {
  let bin = "";
  for (const b of bytes) bin += String.fromCharCode(b);
  return btoa(bin).replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
}

function timingSafeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

function parseRange(header: string | null): { offset: number; length?: number } | undefined {
  if (!header) return undefined;
  const m = /^bytes=(\d+)-(\d*)$/.exec(header.trim());
  if (!m) return undefined;
  const start = Number(m[1]);
  const end = m[2] ? Number(m[2]) : undefined;
  return end !== undefined ? { offset: start, length: end - start + 1 } : { offset: start };
}

function contentTypeFor(key: string): string {
  if (key.endsWith(".m3u8")) return "application/vnd.apple.mpegurl";
  if (key.endsWith(".ts")) return "video/mp2t";
  return "application/octet-stream";
}

function thumbContentType(ext: string): string {
  switch (ext.toLowerCase()) {
    case "png": return "image/png";
    case "webp": return "image/webp";
    default: return "image/jpeg"; // jpg / jpeg
  }
}

function cacheControlFor(key: string): string {
  // Immutable segments: cache aggressively in the browser. Playlists: keep near-fresh.
  if (key.endsWith(".ts")) return "private, max-age=31536000, immutable";
  if (key.endsWith(".m3u8")) return "private, max-age=10";
  return "private, max-age=60";
}
