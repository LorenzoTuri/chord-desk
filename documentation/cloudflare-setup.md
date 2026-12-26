# ChordDesk on Cloudflare

Use one Cloudflare Workers application with Static Assets. The public website
and the Windows OAuth broker deploy together. Cloudflare Pages with Pages
Functions could also host them, but a new application does not need both
products. Cloudflare's free Workers plan is enough to start testing. Domain
registration, if you need a new domain, is separate.

## Local preview

From the repository root:

```powershell
Set-Location hosting/cloudflare
node --test test/worker.test.mjs
npx wrangler dev
```

Open the local URL Wrangler prints. The homepage, privacy policy, and terms
do not need Google credentials. The OAuth routes intentionally fail closed
without configuration. The automated OAuth tests use a fake Google endpoint;
they do not require a Google account.

## Configure a hosted test

The current test origin is `https://chorddesk.lorenzoturi1994.workers.dev`.
Use that exact value for `PUBLIC_ORIGIN` and register
`https://chorddesk.lorenzoturi1994.workers.dev/oauth/callback` in the Google
**Web application** OAuth client. The Windows connection-test build targets
this origin. Changing it later requires updating the Windows app and the
registered Google redirect URI as well.

1. Choose an HTTPS hostname. A `workers.dev` URL is useful for testing; for
   Google production branding, use a hostname under a domain you own and
   can verify, for example `chorddesk.example.com`. Review the public privacy
   policy and terms and add a real support/privacy contact before submitting.
2. Set `PUBLIC_ORIGIN` to the exact HTTPS origin (no path) in the Worker
   environment. If using a custom hostname, attach it to the Worker as a
   **Custom Domain** in Cloudflare.
3. In the same Google Cloud project as the Android OAuth client, make sure
   the Drive API is enabled. Create a **Web application** OAuth client for
   the broker; leave the existing Android client alone. Set its authorized
   redirect URI to `https://<hostname>/oauth/callback` exactly. Keep the app
   **External / Testing** with your test account listed until live testing
   succeeds.
4. In the Worker's **Settings > Variables and Secrets**, add
   `GOOGLE_OAUTH_CLIENT_ID`, `GOOGLE_OAUTH_CLIENT_SECRET`, and
   `OAUTH_SIGNING_KEY`. Store the secret and signing key as encrypted
   secret bindings. Generate a separate cryptographically random signing
   key (at least 32 random bytes, encoded as text). Do not put either
   secret in `wrangler.jsonc`, app source, chat, or logs.
5. Deploy or redeploy from `hosting/cloudflare` using
   `npx wrangler deploy --keep-vars` after confirming the selected
   Cloudflare account and environment. The flag preserves variables
   configured in the dashboard, including `PUBLIC_ORIGIN`. Open the three
   public links in a private browser window to confirm they are reachable
   without signing in.

On Windows, open **Sync > Google Drive > Connect and check access** and
approve access in the browser. The broker handles the
authorization exchange; it is not a Drive proxy and does not receive library
ZIPs. ChordDesk reuses the access token in memory for subsequent Drive
actions until it approaches expiry. Refresh tokens and sign-in persistence
across app restarts are not implemented.

The [Drive setup guide](../src/ChordDesk.Sync.GoogleDrive/README.md#test-the-connection)
walks through choosing a folder and verifying that both devices see it.
The Windows **Choose another Drive folder** button uses Google Picker via
the Worker; enable the Google Picker API in the existing Google Cloud
project and redeploy the Worker before using it. Normal sign-in does not
open the Picker. The first ZIP upload goes directly to Drive after
confirmation, not through the Worker; replacing or merging ZIPs is not
available.

### If Windows returns from Google but sign-in fails

Redeploy from `hosting/cloudflare` with `npx wrangler deploy --keep-vars`
and use the Windows build under `artifacts/visual-studio/windows-folder/`.
Start a fresh connection check rather than reopening the previous browser
address. ChordDesk displays an HTTP status and a safe code, such as
`google_invalid_client` (check that the Worker ID and secret belong to the
same Google Web application OAuth client), `ticket_invalid` (start a fresh
check), or `google_scope_missing` (approve Drive access). Share only the
status shown in ChordDesk, never the browser callback URL or credentials.

If the old Worker returns `google_unreachable` immediately after browser
consent, verify it was redeployed. The old redirect setting was rejected by
the Workers runtime before the request reached Google. The updated Worker
does not follow redirects from Google's token endpoint.

## Google production checklist

1. Verify ownership of the chosen domain in Google Search Console using an
   account with access to the Google Cloud project. Add the domain under
   **Google Auth Platform > Branding > Authorized domains**.
2. Enter these three public URLs in Branding, all on the verified hostname:
   `https://<hostname>/`, `https://<hostname>/privacy`, and
   `https://<hostname>/terms`.
3. Keep the requested Drive scope at `https://www.googleapis.com/auth/drive.file`.
   Verify Windows browser return, token exchange, and read-only Drive access
   with a test account. Verify Windows and Android can access the same
   authorized test folder before enabling writes.
4. When the pages match the actual release behavior, follow Google's
   [branding instructions](https://support.google.com/cloud/answer/15549049)
   and finish any verification Google requests before relying on public
   consent. Hosting the pages alone does not publish or approve the OAuth
   app. Single-ZIP concurrent-write safety is a separate release gate.
