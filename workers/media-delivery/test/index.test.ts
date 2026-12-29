// Minimal unit tests for the media-delivery Worker. Zero extra dependencies: Node's built-in test
// runner + native TypeScript type-stripping (Node >= 22.18 / 23.6). Node provides the same Web APIs
// the Worker uses (Request, Response, Headers, crypto.subtle, btoa); R2 is mocked in-memory.
//   Run: npm test   (from workers/media-delivery/)
import { test } from "node:test";
import assert from "node:assert/strict";
import worker from "../src/index.ts";

const SECRET = "test-signing-secret";
const ID = "11111111-2222-3333-4444-555555555555";
const ORIGIN = "https://myhub.example";

async function sign(message: string, secret: string): Promise<string> {
  const key = await crypto.subtle.importKey("raw", new TextEncoder().encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = new Uint8Array(await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(message)));
  let bin = "";
  for (const b of sig) bin += String.fromCharCode(b);
  return btoa(bin).replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
}

// In-memory stand-in for the R2 binding — only the members the Worker touches.
function mockBucket(objects: Record<string, string>) {
  return {
    async get(key: string) {
      if (!(key in objects)) return null;
      const body = objects[key];
      return {
        body,
        httpEtag: '"etag"',
        size: body.length,
        range: undefined,
        writeHttpMetadata(_h: Headers) {},
        async text() { return body; },
      };
    },
  };
}

function makeEnv(overrides: Record<string, unknown> = {}): any {
  return {
    MEDIA_BUCKET: mockBucket({
      [`videos/${ID}/master.m3u8`]: "#EXTM3U\nv0/index.m3u8\n",
      [`videos/${ID}/v0/seg0.ts`]: "TSDATA",
    }),
    MEDIA_SIGNING_SECRET: SECRET,
    ALLOWED_ORIGIN: ORIGIN,
    ...overrides,
  };
}

const ctx: any = { waitUntil() {}, passThroughOnException() {} };

async function signedUrl(object: string, exp: number): Promise<string> {
  const token = await sign(`${ID}:${exp}`, SECRET);
  return `https://media.example/videos/${ID}/${object}?token=${token}&exp=${exp}`;
}

const now = () => Math.floor(Date.now() / 1000);

test("valid token within the default max TTL (API default 240 min) is served", async () => {
  const res = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 240 * 60)), makeEnv(), ctx);
  assert.equal(res.status, 200);
  assert.equal(await res.text(), "TSDATA");
  assert.equal(res.headers.get("Access-Control-Allow-Origin"), ORIGIN);
});

test("valid playlist request is rewritten with the same token+exp", async () => {
  const exp = now() + 600;
  const url = await signedUrl("master.m3u8", exp);
  const res = await worker.fetch(new Request(url), makeEnv(), ctx);
  assert.equal(res.status, 200);
  const body = await res.text();
  assert.match(body, new RegExp(`v0/index\\.m3u8\\?token=[^&]+&exp=${exp}`));
});

test("correctly signed exp beyond the default max TTL is rejected with 403", async () => {
  const res = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 30 * 24 * 3600)), makeEnv(), ctx);
  assert.equal(res.status, 403);
});

test("MAX_TTL_SECONDS var lowers the bound", async () => {
  const env = makeEnv({ MAX_TTL_SECONDS: "60" });
  const tooLong = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 3600)), env, ctx);
  assert.equal(tooLong.status, 403);
  const ok = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 30)), env, ctx);
  assert.equal(ok.status, 200);
});

test("invalid MAX_TTL_SECONDS falls back to the default", async () => {
  const env = makeEnv({ MAX_TTL_SECONDS: "not-a-number" });
  const ok = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 240 * 60)), env, ctx);
  assert.equal(ok.status, 200);
  const tooLong = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 24 * 3600)), env, ctx);
  assert.equal(tooLong.status, 403);
});

test("expired token is rejected with 403", async () => {
  const res = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() - 10)), makeEnv(), ctx);
  assert.equal(res.status, 403);
});

test("bad signature is rejected with 403", async () => {
  const exp = now() + 600;
  const res = await worker.fetch(
    new Request(`https://media.example/videos/${ID}/v0/seg0.ts?token=AAAA&exp=${exp}`), makeEnv(), ctx);
  assert.equal(res.status, 403);
});

test("unset ALLOWED_ORIGIN sends no CORS headers (no * fallback) but a valid request still works", async () => {
  const env = makeEnv({ ALLOWED_ORIGIN: undefined });
  const res = await worker.fetch(new Request(await signedUrl("v0/seg0.ts", now() + 600)), env, ctx);
  assert.equal(res.status, 200);
  assert.equal(res.headers.get("Access-Control-Allow-Origin"), null);

  const preflight = await worker.fetch(new Request(`https://media.example/videos/${ID}/master.m3u8`, { method: "OPTIONS" }), env, ctx);
  assert.equal(preflight.headers.get("Access-Control-Allow-Origin"), null);

  const forbidden = await worker.fetch(new Request(`https://media.example/videos/${ID}/v0/seg0.ts`), env, ctx);
  assert.equal(forbidden.status, 403);
  assert.equal(forbidden.headers.get("Access-Control-Allow-Origin"), null);
});

test("empty-string ALLOWED_ORIGIN is treated as unset", async () => {
  const env = makeEnv({ ALLOWED_ORIGIN: "" });
  const res = await worker.fetch(new Request(`https://media.example/videos/${ID}/master.m3u8`, { method: "OPTIONS" }), env, ctx);
  assert.equal(res.headers.get("Access-Control-Allow-Origin"), null);
});
