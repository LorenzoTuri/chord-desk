// Unit tests for the OAuth broker — a fake ASSETS binding and fake Google
// fetch stand in for every outside call; nothing here touches the network.
// Run: node --test test/worker.test.mjs

import { test } from "node:test";
import assert from "node:assert/strict";
import { handle } from "../src/worker.mjs";

const ORIGIN = "https://worker.test";
const CLIENT_ID = "123-test.apps.googleusercontent.com";
const CLIENT_SECRET = "test-client-secret";
const SIGNING_KEY = "test-signing-key-with-32-plus-bytes!!";
const GOOGLE_AUTH = "https://accounts.google.com/o/oauth2/v2/auth";
const GOOGLE_TOKEN = "https://oauth2.googleapis.com/token";
const DRIVE_SCOPE = "https://www.googleapis.com/auth/drive.file";

const VERIFIER = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVwx012345"; // 50 url-safe chars
const USER_STATE = "user-state-" + "x".repeat(37); // 48 chars total

function testEnv(overrides = {}) {
  return {
    GOOGLE_OAUTH_CLIENT_ID: CLIENT_ID,
    GOOGLE_OAUTH_CLIENT_SECRET: CLIENT_SECRET,
    OAUTH_SIGNING_KEY: SIGNING_KEY,
    PUBLIC_ORIGIN: ORIGIN,
    ASSETS: { fetch: async (req) => new Response(`asset:${new URL(req.url).pathname}`) },
    ...overrides,
  };
}

// fetch impl that fails loudly — proves a path never reached upstream
const noFetch = () => { throw new Error("upstream fetch must not be called"); };

async function pkceChallenge(verifier) {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(verifier));
  let binary = "";
  for (const byte of new Uint8Array(digest))
    binary += String.fromCharCode(byte);
  return btoa(binary).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

async function startUrl(overrides = {}) {
  const challenge = overrides.challenge ?? await pkceChallenge(VERIFIER);
  const params = new URLSearchParams({
    port: overrides.port ?? "57123",
    state: overrides.state ?? USER_STATE,
    challenge,
  });
  return `${ORIGIN}/oauth/start?${params}`;
}

test("static paths pass through to assets even with no OAuth config", async () => {
  const response = await handle(
    new Request(`${ORIGIN}/privacy`),
    { ASSETS: { fetch: async () => new Response("asset:/privacy") } },
    noFetch);
  assert.equal(response.status, 200);
  assert.equal(await response.text(), "asset:/privacy");
});

test("oauth routes fail closed when secrets are missing", async () => {
  for (const missing of ["GOOGLE_OAUTH_CLIENT_ID", "GOOGLE_OAUTH_CLIENT_SECRET", "OAUTH_SIGNING_KEY", "PUBLIC_ORIGIN"]) {
    const env = testEnv({ [missing]: undefined });
    const response = await handle(new Request(await startUrl()), env, noFetch);
    assert.equal(response.status, 503, missing);
    assert.deepEqual(await response.json(), { error: "unavailable" });
  }
});

test("a short signing key counts as missing config", async () => {
  const env = testEnv({ OAUTH_SIGNING_KEY: "too-short" });
  const response = await handle(new Request(await startUrl()), env, noFetch);
  assert.equal(response.status, 503);
});

test("a malformed PUBLIC_ORIGIN is rejected", async () => {
  for (const origin of ["http://worker.test", "https://worker.test/path", "https://u:p@worker.test", "https://worker.test?q=1"]) {
    const env = testEnv({ PUBLIC_ORIGIN: origin });
    const response = await handle(new Request(await startUrl()), env, noFetch);
    assert.equal(response.status, 400, origin);
  }
});

test("full round trip: start -> google -> callback -> exchange", async () => {
  const challenge = await pkceChallenge(VERIFIER);

  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  assert.equal(start.status, 302);
  const target = new URL(start.headers.get("location"));
  assert.equal(target.origin + target.pathname, GOOGLE_AUTH);
  assert.equal(target.searchParams.get("client_id"), CLIENT_ID);
  assert.equal(target.searchParams.get("redirect_uri"), `${ORIGIN}/oauth/callback`);
  assert.equal(target.searchParams.get("response_type"), "code");
  assert.equal(target.searchParams.get("scope"), DRIVE_SCOPE);
  assert.equal(target.searchParams.get("access_type"), "online");
  assert.equal(target.searchParams.get("code_challenge"), challenge);
  assert.equal(target.searchParams.get("code_challenge_method"), "S256");
  assert.equal(start.headers.get("cache-control"), "no-store");
  assert.equal(start.headers.get("referrer-policy"), "no-referrer");
  const googleState = target.searchParams.get("state");

  const cb = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=google-auth-code-123`),
    testEnv(), noFetch);
  assert.equal(cb.status, 302);
  const local = new URL(cb.headers.get("location"));
  assert.equal(local.protocol, "http:");
  assert.equal(local.hostname, "127.0.0.1");
  assert.equal(local.port, "57123");
  assert.equal(local.pathname, "/authorize/");
  assert.equal(local.searchParams.get("state"), USER_STATE);
  const ticket = local.searchParams.get("code");
  assert.ok(ticket && !ticket.includes("google-auth-code-123"));

  let posted = null;
  const googleFetch = async (url, init) => {
    posted = { url, init };
    return new Response(JSON.stringify({
      access_token: "ya29.test-token",
      expires_in: 3599,
      token_type: "Bearer",
      scope: DRIVE_SCOPE,
      refresh_token: "must-not-surface",
    }), { status: 200, headers: { "content-type": "application/json" } });
  };
  const exchange = await handle(new Request(`${ORIGIN}/oauth/exchange`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ ticket, verifier: VERIFIER }),
  }), testEnv(), googleFetch);
  assert.equal(exchange.status, 200);
  // Caller gets the access token only — refresh_token and extras stripped.
  assert.deepEqual(await exchange.json(), {
    access_token: "ya29.test-token",
    expires_in: 3599,
    token_type: "Bearer",
  });

  assert.equal(posted.url, GOOGLE_TOKEN);
  assert.equal(posted.init.redirect, "manual");
  const form = new URLSearchParams(posted.init.body.toString());
  assert.equal(form.get("client_id"), CLIENT_ID);
  assert.equal(form.get("client_secret"), CLIENT_SECRET);
  assert.equal(form.get("code"), "google-auth-code-123");
  assert.equal(form.get("code_verifier"), VERIFIER);
  assert.equal(form.get("redirect_uri"), `${ORIGIN}/oauth/callback`);
  assert.equal(form.get("grant_type"), "authorization_code");
  assert.equal([...form.keys()].sort().join(","),
    ["client_id", "client_secret", "code", "code_verifier", "grant_type", "redirect_uri"].sort().join(","));
});

test("requests to a different host than PUBLIC_ORIGIN are rejected", async () => {
  const unexpected = (await startUrl()).replace(ORIGIN, "https://preview.worker.test");
  const result = await handle(new Request(unexpected), testEnv(), noFetch);
  assert.equal(result.status, 400);
  assert.equal(result.headers.get("location"), null);
});

test("start rejects bad ports and malformed params", async () => {
  for (const port of ["0", "80", "1023", "65536", "abc", "5712.3", " 57123", "057123"]) {
    const response = await handle(new Request(await startUrl({ port })), testEnv(), noFetch);
    assert.equal(response.status, 400, port);
  }
  for (const state of ["short", "x".repeat(200)]) {
    const response = await handle(new Request(await startUrl({ state })), testEnv(), noFetch);
    assert.equal(response.status, 400, `state:${state.length}`);
  }
  // duplicated named params are ambiguous — reject, don't pick one
  const dup = `${ORIGIN}/oauth/start?port=57123&port=57124&state=${USER_STATE}&challenge=${await pkceChallenge(VERIFIER)}`;
  assert.equal((await handle(new Request(dup), testEnv(), noFetch)).status, 400);
});

test("start never renders input or builds a non-Google redirect", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const response = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const location = response.headers.get("location");
  assert.ok(location.startsWith(GOOGLE_AUTH));
  assert.ok(!location.includes(VERIFIER));
  assert.ok(!location.includes(USER_STATE));
});

test("callback rejects tampered Google state without redirecting", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");

  // corrupt the payload's first char — signature no longer verifies
  const tampered = (googleState[0] === "A" ? "B" : "A") + googleState.slice(1);
  const response = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(tampered)}&code=x`),
    testEnv(), noFetch);
  assert.equal(response.status, 400);
  assert.equal(response.headers.get("location"), null);

  // a raw unsigned state is not a start ticket either
  const foreign = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(USER_STATE)}&code=x`),
    testEnv(), noFetch);
  assert.equal(foreign.status, 400);
});

test("callback forwards a Google denial to the fixed loopback", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");

  const response = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&error=access_denied`),
    testEnv(), noFetch);
  assert.equal(response.status, 302);
  const local = new URL(response.headers.get("location"));
  assert.equal(local.origin, "http://127.0.0.1:57123");
  assert.equal(local.searchParams.get("error"), "access_denied");
  assert.equal(local.searchParams.get("state"), USER_STATE);
  assert.equal(local.searchParams.get("code"), null);
});

test("callback treats a missing code like a denial", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");
  const response = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}`),
    testEnv(), noFetch);
  const local = new URL(response.headers.get("location"));
  assert.equal(local.searchParams.get("error"), "access_denied");
});

test("callback rejects duplicated code params", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");
  const response = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=a&code=b`),
    testEnv(), noFetch);
  assert.equal(response.status, 400);
});

async function validTicket(fetchImpl = noFetch) {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");
  const cb = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=google-auth-code-123`),
    testEnv(), noFetch);
  return new URL(cb.headers.get("location")).searchParams.get("code");
}

function exchangeRequest(body) {
  return new Request(`${ORIGIN}/oauth/exchange`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body,
  });
}

test("exchange rejects a tampered ticket before any upstream call", async () => {
  const ticket = await validTicket();
  const tampered = (ticket[0] === "A" ? "B" : "A") + ticket.slice(1);
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket: tampered, verifier: VERIFIER })),
    testEnv(), noFetch);
  assert.equal(response.status, 400);
  assert.deepEqual(await response.json(), { error: "ticket_invalid" });
});

test("exchange rejects a mismatched PKCE verifier before any upstream call", async () => {
  const ticket = await validTicket();
  const wrongVerifier = "z".repeat(VERIFIER.length);
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: wrongVerifier })),
    testEnv(), noFetch);
  assert.equal(response.status, 400);
  assert.deepEqual(await response.json(), { error: "verifier_mismatch" });
});

test("exchange rejects non-JSON content type and oversized bodies", async () => {
  const ticket = await validTicket();
  const wrongType = await handle(new Request(`${ORIGIN}/oauth/exchange`, {
    method: "POST",
    headers: { "content-type": "text/plain" },
    body: JSON.stringify({ ticket, verifier: VERIFIER }),
  }), testEnv(), noFetch);
  assert.equal(wrongType.status, 400);

  const oversized = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER, pad: "x".repeat(13 * 1024) })),
    testEnv(), noFetch);
  assert.equal(oversized.status, 400);

  const malformed = await handle(
    exchangeRequest("{not json"),
    testEnv(), noFetch);
  assert.equal(malformed.status, 400);
});

test("upstream failure surfaces only a symbolic marker", async () => {
  const ticket = await validTicket();
  const failing = async () => new Response(
    JSON.stringify({ error: "invalid_grant", error_description: "upstream-secret-detail" }),
    { status: 400, headers: { "content-type": "application/json" } });
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), failing);
  assert.equal(response.status, 502);
  const body = await response.text();
  assert.equal(body, JSON.stringify({ error: "google_invalid_grant" }));
  assert.ok(!body.includes("upstream-secret-detail"));
});

test("upstream error codes map to fixed markers", async () => {
  const cases = [
    ["invalid_client", "google_invalid_client"],
    ["unauthorized_client", "google_unauthorized_client"],
    ["redirect_uri_mismatch", "google_redirect_uri_mismatch"],
    ["invalid_request", "google_invalid_request"],
    ["sensitive-custom-message", "google_rejected"],
    [undefined, "google_rejected"],
  ];
  for (const [upstream, expected] of cases) {
    const ticket = await validTicket();
    const fake = async () => new Response(
      JSON.stringify({ error: upstream, error_description: "never-echoed" }),
      { status: 400, headers: { "content-type": "application/json" } });
    const response = await handle(
      exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
      testEnv(), fake);
    assert.equal(response.status, 502, upstream);
    const body = await response.text();
    assert.equal(body, JSON.stringify({ error: expected }));
    assert.ok(!body.includes("never-echoed"));
  }
});

test("a malformed upstream success is rejected without echoing it", async () => {
  const ticket = await validTicket();
  const noToken = async () => new Response(
    JSON.stringify({ note: "unexpected-body" }),
    { status: 200, headers: { "content-type": "application/json" } });
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), noToken);
  assert.equal(response.status, 502);
  assert.deepEqual(await response.json(), { error: "google_token_invalid" });
});

test("an unreachable upstream is a fixed marker", async () => {
  const ticket = await validTicket();
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), async () => { throw new Error("socket exploded"); });
  assert.equal(response.status, 502);
  assert.deepEqual(await response.json(), { error: "google_unreachable" });
});

test("an oversized upstream body is never exposed", async () => {
  const ticket = await validTicket();
  const huge = async () => new Response(
    JSON.stringify({ error: "x".repeat(32 * 1024) }),
    { status: 400, headers: { "content-type": "application/json" } });
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), huge);
  assert.equal(response.status, 502);
  const body = await response.text();
  assert.equal(body, JSON.stringify({ error: "google_rejected" }));
});

test("an upstream redirect is refused, never followed", async () => {
  const ticket = await validTicket();
  let calls = 0;
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), async (url, init) => {
      calls++;
      assert.equal(url, GOOGLE_TOKEN);
      assert.equal(init.redirect, "manual");
      return new Response(null, { status: 307, headers: { location: "https://example.test/not-google" } });
    });
  assert.equal(calls, 1);
  assert.equal(response.status, 502);
  assert.deepEqual(await response.json(), { error: "google_rejected" });
});

test("upstream success with the wrong scope is rejected", async () => {
  const ticket = await validTicket();
  const wrongScope = async () => new Response(JSON.stringify({
    access_token: "tok", expires_in: 3600, token_type: "Bearer", scope: "openid email",
  }), { status: 200, headers: { "content-type": "application/json" } });
  const response = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), wrongScope);
  assert.equal(response.status, 502);
  assert.deepEqual(await response.json(), { error: "google_scope_missing" });
});

// ---- OnePicker folder selection --------------------------------------------

function googleTokenResponse() {
  return new Response(JSON.stringify({
    access_token: "ya29.test-token",
    expires_in: 3599,
    token_type: "Bearer",
    scope: DRIVE_SCOPE,
  }), { status: 200, headers: { "content-type": "application/json" } });
}

async function pickerStart() {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(
    new Request((await startUrl({ challenge })) + "&picker=folder"), testEnv(), noFetch);
  assert.equal(start.status, 302);
  return new URL(start.headers.get("location"));
}

test("picker start forwards only the folder-selection params", async () => {
  const target = await pickerStart();
  assert.equal(target.origin + target.pathname, GOOGLE_AUTH);
  assert.equal(target.searchParams.get("prompt"), "consent");
  assert.equal(target.searchParams.get("trigger_onepick"), "true");
  assert.equal(target.searchParams.get("allow_folder_selection"), "true");
  assert.equal(target.searchParams.get("mimetypes"), "application/vnd.google-apps.folder");
  assert.equal(target.searchParams.get("scope"), DRIVE_SCOPE); // unchanged
});

test("start rejects duplicated or unknown picker values", async () => {
  const base = await startUrl();
  for (const suffix of ["&picker=folders", "&picker=folder&picker=folder", "&picker="]) {
    const response = await handle(new Request(base + suffix), testEnv(), noFetch);
    assert.equal(response.status, 400, suffix);
  }
});

test("picker round trip returns the validated folder id inside the projection", async () => {
  const target = await pickerStart();
  const googleState = target.searchParams.get("state");

  const cb = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=google-auth-code-123&picked_file_ids=folder-id_9`),
    testEnv(), noFetch);
  assert.equal(cb.status, 302);
  const local = new URL(cb.headers.get("location"));
  assert.equal(local.origin, "http://127.0.0.1:57123");
  // the folder id rides the signed ticket — never an extra loopback param
  assert.equal(local.searchParams.get("picked_file_ids"), null);
  const ticket = local.searchParams.get("code");

  const exchange = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), googleTokenResponse);
  assert.equal(exchange.status, 200);
  assert.deepEqual(await exchange.json(), {
    access_token: "ya29.test-token",
    expires_in: 3599,
    token_type: "Bearer",
    folder_id: "folder-id_9",
  });
});

test("an ordinary flow ignores an unsolicited picked_file_ids", async () => {
  const challenge = await pkceChallenge(VERIFIER);
  const start = await handle(new Request(await startUrl({ challenge })), testEnv(), noFetch);
  const googleState = new URL(start.headers.get("location")).searchParams.get("state");

  const cb = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=google-auth-code-123&picked_file_ids=folder-id_9`),
    testEnv(), noFetch);
  assert.equal(cb.status, 302);
  const ticket = new URL(cb.headers.get("location")).searchParams.get("code");

  const exchange = await handle(
    exchangeRequest(JSON.stringify({ ticket, verifier: VERIFIER })),
    testEnv(), googleTokenResponse);
  assert.equal(exchange.status, 200);
  assert.deepEqual(await exchange.json(), {
    access_token: "ya29.test-token",
    expires_in: 3599,
    token_type: "Bearer",
  }); // no folder_id — an unsigned param can never reach the ticket
});

test("picker callback with no picked id maps to the loopback denial", async () => {
  const target = await pickerStart();
  const googleState = target.searchParams.get("state");
  const cb = await handle(
    new Request(`${ORIGIN}/oauth/callback?state=${encodeURIComponent(googleState)}&code=google-auth-code-123`),
    testEnv(), noFetch);
  assert.equal(cb.status, 302);
  const local = new URL(cb.headers.get("location"));
  assert.equal(local.searchParams.get("error"), "access_denied");
  assert.equal(local.searchParams.get("code"), null);
});

test("picker callback rejects malformed or duplicated picked ids", async () => {
  const target = await pickerStart();
  const googleState = encodeURIComponent(target.searchParams.get("state"));
  for (const suffix of [
    "&code=x&picked_file_ids=a&picked_file_ids=b",   // duplicates
    "&code=x&picked_file_ids=folder,other",          // comma — multi-select shape
    "&code=x&picked_file_ids=bad%20id",              // invalid characters
    "&code=x&picked_file_ids=",                      // empty
    "&code=x&picked_file_ids=" + "a".repeat(257),    // too long
  ]) {
    const response = await handle(
      new Request(`${ORIGIN}/oauth/callback?state=${googleState}${suffix}`),
      testEnv(), noFetch);
    assert.equal(response.status, 400, suffix);
    assert.equal(response.headers.get("location"), null); // no redirect on malformed
  }
});

test("method and route dispatch are strict", async () => {
  assert.equal((await handle(new Request(`${ORIGIN}/oauth/start`, { method: "POST" }), testEnv(), noFetch)).status, 405);
  assert.equal((await handle(new Request(`${ORIGIN}/oauth/exchange`), testEnv(), noFetch)).status, 405);
  assert.equal((await handle(new Request(`${ORIGIN}/oauth/unknown`), testEnv(), noFetch)).status, 404);
});
