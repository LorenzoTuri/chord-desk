// ChordDesk — Cloudflare Worker.
//
// Static pages are served by Static Assets; only /oauth/* runs here
// (run_worker_first). The OAuth broker signs compact, short-lived state
// with HMAC-SHA-256, relays the browser to Google's fixed authorization
// endpoint, and exchanges a signed ticket + PKCE verifier for an access
// token on the desktop app's behalf. It issues no redirects from input,
// stores nothing, logs nothing, and never forwards browser credentials
// or provider error bodies.

const GOOGLE_AUTH_URL = "https://accounts.google.com/o/oauth2/v2/auth";
const GOOGLE_TOKEN_URL = "https://oauth2.googleapis.com/token";
const DRIVE_FILE_SCOPE = "https://www.googleapis.com/auth/drive.file";

const START_TTL_MS = 5 * 60 * 1000;
const EXCHANGE_TTL_MS = 60 * 1000;
const MAX_SEALED_CHARS = 8192;
const MAX_CODE_CHARS = 2048;
const MAX_TOKEN_CHARS = 4096;
const MAX_EXCHANGE_BODY_BYTES = 12 * 1024;
const MAX_GOOGLE_BODY_BYTES = 16 * 1024;
const UPSTREAM_TIMEOUT_MS = 10_000;
const MIN_SIGNING_KEY_CHARS = 32;

const URL_SAFE_VALUE = /^[A-Za-z0-9._~-]{43,128}$/;
const PKCE_CHALLENGE = /^[A-Za-z0-9._~-]{43}$/;
const PKCE_VERIFIER = /^[A-Za-z0-9._~-]{43,128}$/;

export default {
  fetch(request, env) {
    return handle(request, env, fetch);
  },
};

export async function handle(request, env, fetchImpl = fetch) {
  const url = new URL(request.url);
  if (!url.pathname.startsWith("/oauth/"))
    return env.ASSETS.fetch(request);

  if (url.pathname === "/oauth/start")
    return request.method === "GET" ? start(url, env) : jsonError(405, "method_not_allowed");
  if (url.pathname === "/oauth/callback")
    return request.method === "GET" ? callback(url, env) : jsonError(405, "method_not_allowed");
  if (url.pathname === "/oauth/exchange")
    return request.method === "POST" ? exchange(request, env, fetchImpl) : jsonError(405, "method_not_allowed");
  return jsonError(404, "not_found");
}

// ---- configuration -------------------------------------------------------

/// Env contract: client id+secret for the Web application OAuth client, a
/// random >=32-char UTF-8 signing key, and the exact HTTPS public origin this
/// Worker is deployed at. Missing secrets fail closed; a malformed or
/// non-matching origin is a config error — never derive a redirect target
/// from the request Host.
function readConfig(env, requestOrigin) {
  const clientId = env?.GOOGLE_OAUTH_CLIENT_ID;
  const clientSecret = env?.GOOGLE_OAUTH_CLIENT_SECRET;
  const signingKey = env?.OAUTH_SIGNING_KEY;
  const publicOrigin = env?.PUBLIC_ORIGIN;
  if (!clientId || !clientSecret || !publicOrigin
      || typeof signingKey !== "string" || signingKey.length < MIN_SIGNING_KEY_CHARS)
    return { missing: true };
  let parsed;
  try {
    parsed = new URL(publicOrigin);
  } catch {
    return { badOrigin: true };
  }
  if (parsed.protocol !== "https:" || parsed.username || parsed.password
      || parsed.pathname !== "/" || parsed.search || parsed.hash)
    return { badOrigin: true };
  if (parsed.origin !== requestOrigin)
    return { badOrigin: true };
  return { clientId, clientSecret, signingKey, origin: parsed.origin };
}

// ---- sealed state (HMAC-SHA-256, verify before parse) ----------------------

function hmacKey(signingKey) {
  return crypto.subtle.importKey(
    "raw", new TextEncoder().encode(signingKey),
    { name: "HMAC", hash: "SHA-256" }, false, ["sign", "verify"]);
}

async function seal(payload, key) {
  const data = new TextEncoder().encode(JSON.stringify(payload));
  const signature = await crypto.subtle.sign("HMAC", key, data);
  return `${b64url(data)}.${b64url(new Uint8Array(signature))}`;
}

async function open(sealed, key, purpose) {
  if (typeof sealed !== "string" || sealed.length === 0 || sealed.length > MAX_SEALED_CHARS)
    return null;
  const dot = sealed.lastIndexOf(".");
  if (dot <= 0)
    return null;
  let data;
  let signature;
  try {
    data = b64urlDecode(sealed.slice(0, dot));
    signature = b64urlDecode(sealed.slice(dot + 1));
  } catch {
    return null;
  }
  if (!await crypto.subtle.verify("HMAC", key, signature, data))
    return null;
  let payload;
  try {
    payload = JSON.parse(new TextDecoder().decode(data));
  } catch {
    return null;
  }
  if (payload?.purpose !== purpose
      || typeof payload.expires !== "number" || payload.expires <= Date.now())
    return null;
  return payload;
}

function b64url(bytes) {
  let binary = "";
  for (const byte of bytes)
    binary += String.fromCharCode(byte);
  return btoa(binary).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

function b64urlDecode(text) {
  if (!/^[A-Za-z0-9_-]+$/.test(text))
    throw new Error("not base64url");
  const binary = atob(text.replaceAll("-", "+").replaceAll("_", "/"));
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++)
    bytes[i] = binary.charCodeAt(i);
  return bytes;
}

// ---- routes ---------------------------------------------------------------

// GET /oauth/start?port=<1024..65535>&state=<43..128>&challenge=<43>
// The desktop app has already opened its loopback listener; we only ever
// send the browser to Google's fixed authorization URL.
async function start(url, env) {
  const config = readConfig(env, url.origin);
  if (config.missing)
    return jsonError(503, "unavailable");
  if (config.badOrigin)
    return jsonError(400, "bad_request");

  const port = singleParam(url, "port");
  const state = singleParam(url, "state");
  const challenge = singleParam(url, "challenge");
  if (port === null || state === null || challenge === null
      || !URL_SAFE_VALUE.test(state) || !PKCE_CHALLENGE.test(challenge))
    return jsonError(400, "bad_request");
  // Canonical decimal only — no whitespace, signs, or leading zeros.
  if (!/^[0-9]+$/.test(port) || String(Number(port)) !== port)
    return jsonError(400, "bad_request");
  const portNumber = Number(port);
  if (portNumber < 1024 || portNumber > 65535)
    return jsonError(400, "bad_request");
  // Optional singleton picker=folder — OnePicker folder selection.
  const picks = url.searchParams.getAll("picker");
  if (picks.length > 1 || (picks.length === 1 && picks[0] !== "folder"))
    return jsonError(400, "bad_request");
  const pickFolder = picks.length === 1;

  const session = await seal(
    { purpose: "start", port: portNumber, state, challenge, pickFolder,
      expires: Date.now() + START_TTL_MS },
    await hmacKey(config.signingKey));

  const target = new URL(GOOGLE_AUTH_URL);
  target.searchParams.set("client_id", config.clientId);
  target.searchParams.set("redirect_uri", config.origin + "/oauth/callback");
  target.searchParams.set("response_type", "code");
  target.searchParams.set("scope", DRIVE_FILE_SCOPE);
  target.searchParams.set("access_type", "online");
  target.searchParams.set("code_challenge", challenge);
  target.searchParams.set("code_challenge_method", "S256");
  target.searchParams.set("state", session);
  if (pickFolder) {
    target.searchParams.set("prompt", "consent");
    target.searchParams.set("trigger_onepick", "true");
    target.searchParams.set("allow_folder_selection", "true");
    target.searchParams.set("mimetypes", "application/vnd.google-apps.folder");
  }
  return redirect(target.toString());
}

// GET /oauth/callback — Google returns here with the sealed start state.
// Every browser-visible outcome is a redirect to the fixed loopback URI;
// nothing about the code or Google error reaches the response body.
async function callback(url, env) {
  const config = readConfig(env, url.origin);
  if (config.missing)
    return jsonError(503, "unavailable");
  if (config.badOrigin)
    return jsonError(400, "bad_request");

  const sealedState = singleParam(url, "state");
  if (sealedState === null)
    return jsonError(400, "bad_request");
  const session = await open(sealedState, await hmacKey(config.signingKey), "start");
  if (session === null
      || !Number.isInteger(session.port) || session.port < 1024 || session.port > 65535
      || typeof session.state !== "string" || typeof session.challenge !== "string")
    return jsonError(400, "bad_request");

  const codes = url.searchParams.getAll("code");
  const errors = url.searchParams.getAll("error");
  if (codes.length > 1 || errors.length > 1)
    return jsonError(400, "bad_request");

  const local = new URL(`http://127.0.0.1:${session.port}/authorize/`);
  local.searchParams.set("state", session.state);
  if (errors.length === 1 || codes.length === 0) {
    local.searchParams.set("error", "access_denied");
    return redirect(local.toString());
  }

  const code = codes[0];
  if (code.length === 0 || code.length > MAX_CODE_CHARS)
    return jsonError(400, "bad_request");

  // Only a signed picker start may carry a folder id — an ordinary flow
  // cannot inject one through the callback URL.
  let folderId = null;
  if (session.pickFolder === true) {
    const picked = url.searchParams.getAll("picked_file_ids");
    if (picked.length > 1)
      return jsonError(400, "bad_request");
    if (picked.length === 1) {
      if (!/^[A-Za-z0-9_-]{1,256}$/.test(picked[0]))
        return jsonError(400, "bad_request");
      folderId = picked[0];
    }
    if (folderId === null) {
      // picker closed or returned nothing — same loopback denial
      local.searchParams.set("error", "access_denied");
      return redirect(local.toString());
    }
  }

  // The raw authorization code only ever crosses inside a signed,
  // short-lived ticket — the desktop treats it as its opaque SDK code.
  const ticket = await seal(
    { purpose: "exchange", code, challenge: session.challenge,
      ...(folderId === null ? {} : { folderId }), expires: Date.now() + EXCHANGE_TTL_MS },
    await hmacKey(config.signingKey));
  local.searchParams.set("code", ticket);
  return redirect(local.toString());
}

// POST /oauth/exchange — {ticket, verifier}; the only route that calls Google.
async function exchange(request, env, fetchImpl) {
  const config = readConfig(env, new URL(request.url).origin);
  if (config.missing)
    return jsonError(503, "unavailable");
  if (config.badOrigin)
    return jsonError(400, "origin_mismatch");

  const contentType = (request.headers.get("content-type") ?? "").split(";")[0].trim();
  if (contentType !== "application/json")
    return jsonError(400, "bad_request");

  const body = await readBounded(request);
  if (body === null)
    return jsonError(400, "bad_request");
  let payload;
  try {
    payload = JSON.parse(body);
  } catch {
    return jsonError(400, "bad_request");
  }
  if (payload === null || typeof payload !== "object" || Array.isArray(payload)
      || typeof payload.ticket !== "string" || typeof payload.verifier !== "string"
      || !PKCE_VERIFIER.test(payload.verifier))
    return jsonError(400, "bad_request");

  const ticket = await open(payload.ticket, await hmacKey(config.signingKey), "exchange");
  if (ticket === null
      || typeof ticket.code !== "string" || ticket.code.length === 0 || ticket.code.length > MAX_CODE_CHARS
      || typeof ticket.challenge !== "string")
    return jsonError(400, "ticket_invalid");

  // PKCE S256 proof BEFORE any upstream call — a verifier that does not
  // match the challenge inside the signed ticket never reaches Google.
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(payload.verifier));
  if (b64url(new Uint8Array(digest)) !== ticket.challenge)
    return jsonError(400, "verifier_mismatch");

  const form = new URLSearchParams();
  form.set("client_id", config.clientId);
  form.set("client_secret", config.clientSecret);
  form.set("code", ticket.code);
  form.set("code_verifier", payload.verifier);
  form.set("redirect_uri", config.origin + "/oauth/callback");
  form.set("grant_type", "authorization_code");

  let response;
  try {
    response = await fetchImpl(GOOGLE_TOKEN_URL, {
      method: "POST",
      headers: { "content-type": "application/x-www-form-urlencoded" },
      body: form,
      // Workers supports manual redirects without an extra compatibility flag.
      redirect: "manual",
      signal: AbortSignal.timeout(UPSTREAM_TIMEOUT_MS),
    });
  } catch {
    return jsonError(502, "google_unreachable");
  }
  // Refuse to follow: credentials never go to a redirected endpoint.
  if (response.status >= 300 && response.status < 400)
    return jsonError(502, "google_rejected");

  // Bound the upstream body before parsing; only Google's symbolic `error`
  // code is mapped — descriptions, URLs, and raw bodies never leave here.
  const googleText = await readBounded(response, MAX_GOOGLE_BODY_BYTES);
  let token = null;
  if (googleText !== null) {
    try {
      token = JSON.parse(googleText);
    } catch {
      token = null;
    }
  }
  if (!response.ok)
    return jsonError(502, googleErrorCode(token?.error));

  if (token === null || typeof token !== "object"
      || typeof token.access_token !== "string"
      || token.access_token.length === 0 || token.access_token.length > MAX_TOKEN_CHARS
      || !Number.isInteger(token.expires_in) || token.expires_in <= 0
      || typeof token.token_type !== "string" || token.token_type.toLowerCase() !== "bearer")
    return jsonError(502, "google_token_invalid");
  if (typeof token.scope !== "string" || !token.scope.split(" ").includes(DRIVE_FILE_SCOPE))
    return jsonError(502, "google_scope_missing");

  // Sanitized projection — refresh tokens and any extra provider fields
  // never leave the worker; the validated picker folder id rides inside the
  // signed ticket, not Google's response.
  return json(200, {
    access_token: token.access_token,
    expires_in: token.expires_in,
    token_type: "Bearer",
    ...(typeof ticket.folderId === "string" ? { folder_id: ticket.folderId } : {}),
  });
}

function googleErrorCode(error) {
  switch (error) {
    case "invalid_client": return "google_invalid_client";
    case "unauthorized_client": return "google_unauthorized_client";
    case "invalid_grant": return "google_invalid_grant";
    case "redirect_uri_mismatch": return "google_redirect_uri_mismatch";
    case "invalid_request": return "google_invalid_request";
    default: return "google_rejected";
  }
}

async function readBounded(message, maxBytes = MAX_EXCHANGE_BODY_BYTES) {
  if (message.body === null)
    return "";
  const reader = message.body.getReader();
  const chunks = [];
  let total = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done)
        break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel();
        return null;
      }
      chunks.push(value);
    }
  } catch {
    return null;
  }
  const all = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    all.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return new TextDecoder().decode(all);
}

function singleParam(url, name) {
  const values = url.searchParams.getAll(name);
  return values.length === 1 ? values[0] : null;
}

// ---- responses -------------------------------------------------------------

function redirect(location) {
  return harden(new Response(null, { status: 302, headers: { location } }));
}

function jsonError(status, marker) {
  return json(status, { error: marker });
}

function json(status, payload) {
  return harden(new Response(JSON.stringify(payload), {
    status,
    headers: { "content-type": "application/json" },
  }));
}

function harden(response) {
  response.headers.set("cache-control", "no-store");
  response.headers.set("referrer-policy", "no-referrer");
  response.headers.set("x-content-type-options", "nosniff");
  return response;
}
