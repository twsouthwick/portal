# Developer Guide

For Digital Fortress features, configuration, and deployment, see the [user guide](README.md).
This document covers local development, implementation boundaries, builds, tests,
the native client, and CI.

## Local setup

The repository pins the .NET SDK in [`global.json`](global.json) (currently
.NET 11.0.100). The web frontend and native client use Node.js; CI uses Node.js
24. Install the Aspire CLI 17.0.0 to run the local application topology.

The VS Code devcontainer installs the pinned SDK, Aspire CLI, Node.js 24, and
Docker-in-Docker. The local identity provider also needs Docker, OpenSSL, and a
trusted .NET development HTTPS certificate. The following setup is for a local,
single-user development machine, not a shared or production deployment.

Run these commands in the same environment as the AppHost and Docker daemon:

```bash
dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
mkdir -p "$HOME/.aspnet/digital-fortress-authelia"
chmod 700 "$HOME/.aspnet/digital-fortress-authelia"
dotnet dev-certs https --format PEM --no-password -ep "$HOME/.aspnet/digital-fortress-authelia/cert.pem"
openssl genrsa -out "$HOME/.aspnet/digital-fortress-authelia/oidc.pem" 2048
chmod 600 "$HOME/.aspnet/digital-fortress-authelia/cert.key" "$HOME/.aspnet/digital-fortress-authelia/oidc.pem"
dotnet user-secrets set Parameters:digital-fortress-client-secret digital-fortress-development-secret --project DigitalFortress.AppHost
for name in authelia-session-secret authelia-storage-key authelia-oidc-hmac-secret; do
  dotnet user-secrets set "Parameters:$name" "$(openssl rand -base64 48)" --project DigitalFortress.AppHost
done
```

The export contains an **unencrypted private key**. Keep the directory private,
never commit or share it, and do not expose this development identity provider
to an untrusted network. The sample accounts, one-factor policy, and client
secret are deliberately insecure and local-only. User secrets are stored
unencrypted on the development machine. The client secret must match the
development-only hash in `DigitalFortress.AppHost/Authelia/configuration.yml`.

The .NET 11 development certificate includes `localhost` and
`*.dev.localhost`; an older certificate may not. Check with
`openssl x509 -in "$HOME/.aspnet/digital-fortress-authelia/cert.pem" -noout -ext subjectAltName`.
If necessary, run `dotnet dev-certs https --clean`, trust a newly generated
certificate, and repeat the export. On Linux, .NET/OpenSSL may require
`SSL_CERT_DIR="$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs"` in the
AppHost environment. Follow the [dev-certs documentation](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-dev-certs)
for platform/browser trust; `--check --trust` must succeed and the browser
must trust the same certificate. Ensure `auth.dev.localhost` resolves to the
development host (normally loopback) and is excluded from any HTTP proxy.

In a devcontainer, the Docker daemon must be able to access the exported files
at the same absolute path. Port-forward 8080, 6100 and 6110 to the browser host,
and trust the *public* development certificate in that browser's trust store;
trust inside the devcontainer alone does not establish host browser trust. Do
not copy the private key to the browser host. The Digital Fortress profiles run as
processes alongside the AppHost, not as containers: both their backchannel and
the browser use `https://auth.dev.localhost:8080` as the issuer. A separately
containerized Digital Fortress requires explicit DNS/routing to the host and the public
certificate in its trust store; `localhost` inside it is not the host. This
topology does not configure that separate container deployment.

Then run:

```bash
aspire run
```

The AppHost starts Authelia at `https://auth.dev.localhost:8080` and launches
the `media` (`https://localhost:6110`) and `admin`
(`https://localhost:6100`) web profiles. Use either development account:

| Username | Password | Groups |
| --- | --- | --- |
| `admin` | `admin` | `admin`, `media` |
| `media` | `media` | `media` |

Authelia stores its local database in the Docker volume `digital-fortress-authelia-data`.
To reset its sessions and consent, stop Aspire and remove that volume with
`docker volume rm digital-fortress-authelia-data`. Changing the storage encryption key
also requires resetting the volume. Re-export the HTTPS certificate after
regenerating it, and restart Aspire; regenerate `oidc.pem` only when prepared to
invalidate existing OIDC signing keys. To remove local secrets, use
`dotnet user-secrets clear --project DigitalFortress.AppHost` and remove the private
directory. Digital Fortress logout clears its own cookie, not the Authelia session.

The `digital-fortress-web` client is confidential and uses authorization code with PKCE
and the `groups` scope. The Authelia client claims policy includes `groups` and
`name` in the ID token for Digital Fortress, which currently does not fetch userinfo.
The separate `digital-fortress-native` development client is public and uses PKCE with
S256, a loopback callback, `offline_access`, and an RS256 access token for
`digital-fortress-api`. The AppHost sets `Oidc__NativeScopes` to
`openid groups offline_access`. The shared claims policy's `access_token`
list places `groups` in that access JWT; see the native-client notes in
`docs/deployment.md`.

The authenticated `GET /api/manifest` endpoint accepts a signed JWT access
token whose issuer matches `Oidc:Authority`, whose audience matches
`Oidc:ApiAudience` (default `digital-fortress-api`), and whose `groups` claims carry the
user's Digital Fortress roles. The `digital-fortress-web` client uses ID-token claims for web
sign-in. The local `digital-fortress-native` client's access JWT satisfies this contract;
Authelia 4.39.16 or later is required for the `access_token` claims policy.
`GET /api/manifest/changes` accepts the same token and streams `changed` and
`unavailable` server-sent events, with heartbeat comments, until the token
expires.

### Account-private profile API

`/api/profile` uses the same validated JWT bearer boundary as `/api/manifest`;
web cookies are not accepted by these HTTP endpoints. Authenticated Blazor
callers use the scoped `UserProfileService` in process with their circuit
principal. Both paths enforce the same validation and conditional-write
semantics. Ownership is the configured stable `UserProfile:InstanceId` plus
validated `iss` and `sub`, never email, display name, or client-supplied scope.
Configure `UserProfile:Namespace` and the profile CRD/RBAC as described in
[`docs/deployment.md`](docs/deployment.md). Missing or unavailable storage
returns `503`, not an empty success.

The browser Hide offline apps switch calls this service in process, using the
current profile ETag. Initial interactive loading and **Refresh preference**
read the server; refresh discards unsaved drafts. Account-scoped invalidations
also refresh open browser circuits, retaining an unsaved value and its original
validator until a conflict is reported. Stale saves refetch but require an
explicit retry. Legacy browser migration uses the separate failure-propagating
`IPreferenceMigrationStorage`, not the fallback-returning local-storage helpers.
Its `hideOfflineApps.accountMigration.v1` journal uses Web Locks for cross-tab
claims and binds a pending UUID/value to an opaque instance/issuer/subject hash.
Import or safe skip is recorded before removal; uncertain responses replay the
same UUID. Switching scope abandons a pending import and retains the legacy key.
Invalid data, unavailable storage/locking, and cleanup failures are visible.
The unscoped old key cannot identify its previous owner. Browser click history
and the browsing-layout preference are unchanged.

Browser personal sites use the circuit-scoped `BrowserPersonalSites` model in
the same process: creation calls `CreateSiteAsync` and edits/deletes send
site-scoped merge patches, each with the current ETag. Stale (`412`) or
missing-site (`404`) writes refresh the list and ETag but keep the draft for an
explicit retry. `BrowserProfileSnapshots` shares successful writes so the Hide
offline apps preference and personal sites in one circuit keep the latest ETag.
It arbitrates reads and write responses by circuit revision; when a successful
write is overtaken, it re-reads rather than treating opaque ETags as ordered.
If that revalidation fails, the UI distinguishes a confirmed write from an
unavailable current profile.
`SiteProvider` composes personal sites with the filtered managed catalog only
for presentation; entries are identified by `(SiteInfo.Source, Id)` and
personal sites are never click-tracked or added to the shared catalog snapshot.

The native client reads the same profile through its Rust session and sends
conditional bearer-authenticated updates without exposing tokens to the WebView.
Startup and manual **Refresh** load the preference; a disconnected cached value
is stale and read-only, and failed saves retain a visible draft for explicit
retry. Its separate encrypted profile cache is scoped to the origin, server
instance, validated issuer and subject. A distinct credential-store key prevents
manifest-key rotation from invalidating it; without secure storage the profile
remains in memory. The old WebView key is unscoped, may belong to a prior user,
and is imported automatically with a scoped, idempotent journal; pending values
are retained on failure and never transferred to a different scope. The native
origin, credentials, managed catalog cache, and Browse sites choice stay local.
The same Rust profile view carries validated personal sites. The WebView
composes `managed:<id>` and `personal:<uuid>` entries for presentation only,
leaving the encrypted managed manifest unchanged. `save_personal_site` sends
POST creation or a site-scoped conditional merge PATCH for edits and deletion;
creation inserts the validated normalized server response and its UUID into
the preceding profile with the returned ETag. Preference writes and site writes
share that snapshot. Conflict/missing-site responses refresh without replaying
the mutation; the inline editor retains same-scope input for explicit retry.
Both personal system-browser and embedded launches resolve the source-qualified
ID in Rust against the active validated account profile, including its approved
encrypted cache. Personal entries remain visible without a managed manifest,
including during managed-catalog `503` responses, and have no health probes or
managed authorization/content. HTTPS embedded launches retain the existing
isolated webview and origin policy.

Native open website tabs are tracked by the trusted Rust host, using
source-qualified site IDs rather than frontend-supplied URLs. Desktop tabs own
separate remote child webviews beneath trusted chrome in the original app
window; Android's native viewer retains separate WebViews above the catalog
within its original activity. Both catalog and frame expose a grid-icon button
that opens an in-app overview for selecting a tab, closing one, or closing all.
Back dismisses the overview before following page history. Catalog and
empty-history Back retain live page/history state.
Overview updates retain keyboard focus by tab identity and action, falling back
to a neighboring tab or the catalog control when a focused tab closes.
Android retains trusted tab identities across catalog activity recreation and
rebuilds lost WebViews only from their validated entry URLs. Native user
mutations notify Rust directly, independently of hidden catalog polling; the
host reads the latest native snapshot under its lifecycle lock and forwards
storage warnings to the foreground viewer.
Live catalog/profile updates also reconcile tab scope without waiting for UI
polling. Restoration pins its original account/instance and validates the
current catalog/profile before each destination lookup and retry. Unreadable
saved-tab storage is reported without hiding live controls; Close all can
explicitly discard the saved list, including when no live tabs remain.

Restart restoration uses a separate `open-tabs` encrypted file scoped to origin,
server instance, issuer, and subject, protected by the existing secure profile
cache key. It stores ordered site identities and the selected identity only.
Restoration waits for current catalog and profile validation and resolves each
identity again; only valid, launchable HTTPS destinations reopen. No visited URL,
remote title, history, cookie, or token is serialized. The tab list is removed
on explicit sign-out and account/instance changes. Without secure storage, tabs
remain in memory with an explicit restoration warning. Failed persistence and
restoration offer explicit retry controls.

Run migration storage tests with
`node --test DigitalFortress.Web/ts/preference-migration.test.mjs` (Node.js 24),
and account behavior with
`dotnet test DigitalFortress.Web.Tests/DigitalFortress.Web.Tests.csproj --filter FullyQualifiedName~BrowserOfflinePreferenceTests`.

| Method and path | Request | Success |
| --- | --- | --- |
| `GET /api/profile` | Bearer token | `200` complete profile and strong `ETag` |
| `PATCH /api/profile` | `application/merge-patch+json`, `If-Match` | `200` updated profile and `ETag` |
| `POST /api/profile/sites` | `application/json`, `If-Match`, editable site fields | `201` normalized site fields plus server-issued UUID `id` and `ETag` |
| `POST /api/profile/migrations/hide-offline-apps` | `application/json`, `If-Match`, UUID `idempotencyId` and boolean `hideOfflineApps` | `200` `{ "outcome": "imported" | "skipped", "profile": { ... } }` and `ETag` |
| `DELETE /api/profile` | `If-Match` | `204`, no body, new `ETag` |

GET returns `{ "schemaVersion": 1, "instanceId": "...", "settings": {},
"sites": {} }` for an absent profile without creating it. Sparse settings keep
an absent `hideOfflineApps` distinguishable from explicit `false`; its UI
default remains false. Personal sites are keyed by UUID, independently of
their URLs, and remain separate from managed catalog/content authorization.

Every mutation requires one specific strong `If-Match`: missing returns
`428`, stale returns `412`, and weak, wildcard, malformed or multiple tags
return `400`. PATCH edits/removes existing site IDs only; creation uses POST.
Omitted members remain unchanged, null removes members, and categories arrays
replace as a whole. Null `settings` or `sites` clears that map; responses still
contain both maps. Duplicate members and unknown/read-only keys are rejected,
even when null. Names, descriptions, URLs and categories are edge-trimmed;
categories are deduplicated case-insensitively within each site. URLs must be
absolute HTTP(S) without user information and are never fetched. Complete
profiles are limited to 256 KiB serialized UTF-8 and 100 sites; request bodies
are limited to 256 KiB and return `413` when oversized. Other field limits are
defined in the [site catalog design](docs/intent/site-catalog/site-catalog-design.md).

Migration imports only an unset preference, including legacy false. Explicit
values, preference removal and reset win over later imports. Identical
idempotency ID/body retries replay the recorded outcome with the *current*
profile and ETag, even if the supplied ETag is stale; a changed body with that
ID returns `409`. Outcome and preference are persisted atomically on first
creation as well as updates. Reset retains generation and migration metadata.
Migration metadata is bounded to 64 KiB; exhaustion returns `413`, never
silently evicting an outcome.

All profile HTTP responses use `Cache-Control: private, no-store`; ETags are
concurrency validators, not permission to use shared HTTP caching. Native
offline caching must remain encrypted and account/instance-scoped. Errors use
problem details. The authenticated Development-only OpenAPI document includes
the profile endpoints, request schemas, bearer security and conditional headers.
Operators must verify compatible web ID-token and native access-token
issuer/subject values before enabling shared profiles with their OIDC provider.
Pairwise subjects remain isolated; they are never joined by email.

`GET /api/profile/changes` is a bearer-only SSE stream of account-scoped
`changed` or `unavailable` invalidations and heartbeat comments. It carries
no profile fields or identifiers. Establish the stream before the first
profile read, re-fetch on connection, reconnection, and invalidation, and
repeat a read if another invalidation arrives during it. ETags are opaque
equality validators; discard obsolete responses and use the latest accepted
ETag for conditional writes. The stream closes at token expiry, so clients
refresh credentials and reconnect. Blazor circuits use the in-process
`UserProfileService.Subscribe` method before their first profile read and
dispose it on account changes or circuit shutdown. `BrowserProfileObserver`
coalesces invalidations, re-reads on recovery, and dispatches accepted updates
to the renderer. It reports monitoring unavailability separately from profile
and managed-catalog failures. Native client presentation still uses manual
refresh. Profile-watch failures do not signal the managed catalog stream;
`unavailable` indicates notification delivery is unsynchronized, not
necessarily that an individual profile read has failed.

To check the bundled site roles, sign in as `admin` and verify Site 1 and
`/site1/content/icon.png` are accessible. In a separate browser session, sign
in as `media`: the admin-only sites should be hidden and that content URL
should be denied. For media-only sites, supply your own `SITE_PATH` manifest
with a `media` role as described in the user guide.

## Build and test

From the repository root, install the web dependencies, restore, build, and run
the .NET tests:

```bash
npm ci --prefix DigitalFortress.Web
dotnet restore DigitalFortress.slnx
dotnet build DigitalFortress.slnx
dotnet test DigitalFortress.slnx
```

`DigitalFortress.Web/DigitalFortress.Web.csproj` invokes the matching npm build before a .NET
build, and installs npm dependencies if `node_modules` is absent. Debug builds
use the frontend development build; non-Debug builds use the production build.
The .NET tests are in `DigitalFortress.Web.Tests` and `DigitalFortress.Kubernetes.Tests`.

`DigitalFortress.AotSmokeTests` is a separate native regression executable,
not an xUnit project. On a Linux x64 host with Native AOT compiler prerequisites,
run it with:

```bash
dotnet publish DigitalFortress.AotSmokeTests/DigitalFortress.AotSmokeTests.csproj -c Release -r linux-x64
artifacts/publish/DigitalFortress.AotSmokeTests/release_linux-x64/DigitalFortress.AotSmokeTests
```

Use `linux-arm64` on an ARM64 host. CI runs both native variants before packing
the server images. The harness checks production watch decoding, including
bookmarks and Status errors, and Blazor antiforgery token restoration using
the server's shared metadata roots.

The native client has its own end-to-end tests, documented under
[Native client](#native-client). CI runs the .NET tests, Helm chart lint, and
native client smoke/UI checks. See [CI and contribution checks](#ci-and-contribution-checks)
for the current workflow coverage.

## Frontend development

Both frontends use Vite and strict TypeScript checking. Web sources are in
`DigitalFortress.Web/ts` and `DigitalFortress.Web/css`; Vite bundles them into
the generated, gitignored `DigitalFortress.Web/wwwroot/dist`.

```bash
cd DigitalFortress.Web
npm ci
npm run build   # type-check and create a production bundle
npm run dev     # type-check and create a development bundle
npm run watch   # watch TypeScript and bundle changes
npm run clean   # remove generated output
node --test frontend-build.test.mjs  # validate both Web bundle modes
```

`IClientBrowserSession` is the browser-interoperability boundary used by Razor
components. TypeScript helpers include private-mode detection, app-protocol
launching, and opening URLs in a new tab; use the service rather than invoking
the bundled JavaScript directly.

## Project boundaries

- `DigitalFortress.AppHost` owns Aspire resource and local profile wiring.
- `DigitalFortress.ServiceDefaults` owns shared Aspire defaults such as telemetry,
  health checks, service discovery, and HTTP resilience.
- `DigitalFortress.Web` is the Blazor Interactive Server application. `Program.cs` is
  its composition root.
- `DigitalFortress.Core` owns the site provider abstractions and catalog model
  (`IDigitalFortressProvider`, `SiteInfo`, `DigitalFortressDetails`,
  `ISiteStatusProvider`, and `DigitalFortressProviderBuilder`).
- `DigitalFortress.Kubernetes` owns the Kubernetes integration: the
  `DigitalFortressSite` catalog provider, pod-backed site status, and the
  Secret-backed Data Protection key repository.
- `DigitalFortress.Web/Services` owns Digital Fortress/site loading, Markdown conversion, and
  click tracking. Sites may come from a directory or ZIP selected by
  `SITE_PATH`.
- `DigitalFortress.Web/Browser` owns browser and JavaScript interop.
- `DigitalFortress.Web/ts` and `DigitalFortress.Web/css` are frontend sources; generated bundles
  belong in `DigitalFortress.Web/wwwroot/dist`.
- `DigitalFortress.Web.Tests` contains the web application tests;
  `DigitalFortress.Kubernetes.Tests` contains the Kubernetes integration tests.
- Shared project settings (target framework, nullable, implicit usings,
  `runtime-async`, and test package references for `*.Tests` projects) live in
  `Directory.Build.props` and `Directory.Build.targets`.
- `DigitalFortress.Client` is a standalone Tauri v2 client. It checks and saves a
  manually entered Digital Fortress URL, signs in through the system browser, and shows
  the cached, refreshed site list.

### Site status

`ISiteStatusProvider<TSite>.GetSiteStatusAsync` returns `SiteStatus.Available`
or `SiteStatus.Unavailable`; errors propagate as exceptions.
`KubernetesSiteStatusProvider` evaluates optional `podSelector.matchLabels`
against same-namespace Running, Ready, non-terminating pods.
`KubernetesDigitalFortressProvider` uses this service for catalog and individual
lookup, setting `SiteInfo.IsAvailable` without removing offline sites or content.
It accepts an implementation through
its `siteStatusProvider` constructor parameter. `AddKubernetes()` also honors a
registered `ISiteStatusProvider<KubernetesDigitalFortressSiteResource>`; otherwise it
creates the default service using the provider's Kubernetes client.
The client manifest includes additive boolean `isAvailable` (schema version 1);
the Rust DTO/cache and older responses default it to true when absent.
The web search controls and shared native UI remember `hideOfflineApps` in
local storage; offline launches are disabled while guides remain available.

## Native client

`DigitalFortress.Client` is a standalone Tauri v2 client. It checks and saves an
untrusted Digital Fortress origin, signs in with the system browser, and consumes the
authenticated `GET /api/manifest` endpoint to display the authorized site list.
`DigitalFortress.Web` remains the Digital Fortress UI, catalog, and authorization boundary; the
client does not read site files or Kubernetes resources directly. The
client's Tauri frontend output is `DigitalFortress.Client/dist`, separate from
`DigitalFortress.Web/wwwroot/dist`. The native app uses the Digital Fortress
name and concentric-walls mark. Its app-owned screens and embedded navigation frame
follow the system light/dark setting with Fluent-style neutral surfaces and
blue actions. Category tiles and site icons retain their colors; remote site
content keeps its own styling. `DigitalFortress.Client/src/theme.css` defines
the shared webview theme, and the Android frame mirrors it in `EmbeddedFrame.kt`.

### Embedded site navigation

Open in app uses a separate browser session and an app-owned header row:
"← Site name · Page title". The page title is the site page's document title,
"Sign in" on the identity provider, and hidden elsewhere; it truncates before
the site name. A thin progress bar under the header tracks later page loads.
Back follows the embedded webview's history and returns to the launching site
details when no history remains; Android's Back button and gesture follow the
same path. Returning preserves embedded cookies; Digital Fortress sign-out
closes the view and clears them. The system-browser Open site
action is unchanged.

On Linux and Windows, `embedded-frame.html` is trusted local chrome and the
site is a separate child webview with no remote IPC capabilities. Tauri's
`unstable` feature supplies the desktop child-webview API. Frame commands
check the calling webview and window labels. On Android, `EmbeddedFrame.kt`
adds native controls and a Back callback to `EmbeddedSiteViewer`. The native
plugin overlays plain WebViews without a Tauri bridge on the original catalog
activity, hiding its launching content only while browsing. No second activity
or task is started. Rust supplies only the authorized site and validated issuer;
the viewer applies the same exact-origin restrictions. Closing destroys only
the embedded WebView, not Digital Fortress. A lifecycle observer pauses,
resumes, and releases native views with the catalog activity. The cookie-clear
plugin also packages this viewer and chrome.

Android private-mode task previews use the original Activity's
`setRecentsScreenshotEnabled(false)` on API 33+, and `FLAG_SECURE` on API
24–32. The latter also restricts screenshots, screen recording, and insecure
display capture. Rust establishes protection before enabling private mode.
After exit or sign-out, the trusted frontend acknowledges its normal-mode
reset; the plugin waits for the catalog WebView's visual-state callback and
subsequent draw before releasing protection. Activity recreation reapplies
the in-memory policy. Failed release retains protection and exposes a Retry
action; Refresh also retries. External app tasks and desktop capture policies
are unchanged.

Run the frontend regressions with
`node --test DigitalFortress.Client/tests/embedded-frame.test.ts DigitalFortress.Client/tests/sites.test.ts DigitalFortress.Client/tests/theme.test.ts`.
After `npm run tauri -- android init --ci` and an Android build have generated
the Gradle project and plugin wiring, run
`cd DigitalFortress.Client/src-tauri/gen/android && ./gradlew :tauri-plugin-embedded-cookie-clear:testDebugUnitTest`.
These Android unit tests exercise frame controls, system-theme changes,
contrast, Back dispatch, cookie retention, narrow layout, and API 32/33/35
private-preview policy and lifecycle behavior through
Robolectric; they do not replace testing embedded browsing and gestures on a
device. Verify private catalog and viewer content in the actual Android system
Recent apps screen on both sides of the API 33 boundary, including rotation,
backgrounding, rapid mode changes, timeout, and sign-out. Verify that ordinary
screenshots and recording remain available on API 33+ and are restricted on
API 24–32 while protected.

The UI follows the system light/dark setting, and its concentric-walls mark
doubles as the app icon and the web service icon. To change the icon, edit
`src-tauri/icon-source/*.svg` (keep the inline brand SVG and onboarding art in
`index.html` in sync) and regenerate with
`cd DigitalFortress.Client/src-tauri && npx tauri icon icon-source/icon.json`, then
delete the generated `icons/ios` and `icons/64x64.png`. The Android workflows
copy `icons/android` into the generated project after `tauri android init`.

Then refresh the web icons in `DigitalFortress.Web/wwwroot` (the tests require
`icon.svg` to be byte-identical to `app-icon.svg`): copy `app-icon.svg` to
`icon.svg`, and render the PNGs with ImageMagick, for example
`magick -background none -density 2400 icon.svg -resize 32x32 PNG32:favicon.png`
(also `icon-192.png` and `icon-512.png`). For `apple-touch-icon.png` (180) and
`icon-maskable-512.png`, render a full-bleed copy with `rx="14"` removed; the
maskable copy also wraps the mark in
`transform="translate(32 32) scale(.75) translate(-32 -32)"` to stay inside the
safe zone.

### Manual Digital Fortress URL onboarding

The user enters the Digital Fortress's HTTPS address; the client normalizes it to an
origin and first checks for an optional externally supplied
`/.well-known/digital-fortress/manifest.json` document:

```json
{"origin":"https://digital-fortress.example.com"}
```

The document names the Digital Fortress origin and must be served directly by the
entered host; DigitalFortress.Web does not host it. If that host normally redirects,
configure an exception for the discovery path. A `404` or `302` skips
discovery and uses the entered origin without following a redirect. Other errors,
including other redirects and invalid documents, are reported. The Rust host
then sends one unauthenticated `GET /api/manifest` to the selected origin.
Both requests use normal certificate validation, no redirects, and a ten-second
timeout. A `401` bearer challenge means the Digital Fortress was found.
The user must confirm before the origin is saved as `digital-fortress.json` in the
application configuration directory. The saved origin is not treated as
trusted or authenticated. Android currently validates certificates only
against public CAs, so a private CA is unsupported there. The logic lives in
the Tauri-free `digital-fortress-onboarding` crate and is tested without WebKitGTK:

```bash
cd DigitalFortress.Client/src-tauri
cargo test --locked -p digital-fortress-onboarding
```

After the origin is saved, the client signs in with the system browser using
the public `digital-fortress-native` OIDC client (authorization code with PKCE). Desktop
builds receive the callback on `http://127.0.0.1:49152/oidc-callback`; Android uses
`digital-fortress:/oidc-callback`. Both must be registered with the provider
(see `docs/deployment.md`). The refresh token and a random cache key are kept
in the OS credential store (Secret Service, Windows Credential Manager, or the
Android keystore); the manifest is cached encrypted in the app data directory
so the site list appears immediately on the next launch while a refresh runs.
While signed in, the Rust host keeps one `GET /api/manifest/changes`
server-sent-event subscription open with the same bearer token. A `changed`
event or reconnect revalidates the manifest and pushes the new view to the
UI; `unavailable` or a manifest `503` hides the catalog and deletes its cache
until a successful refresh. The gear in the catalog header opens Settings,
which shows the connected address, refresh status (including reconnection)
with a manual Refresh, the Hide offline apps switch, Sign out, and the app and
website versions. Back returns to the previous catalog view.
The site list starts with category buttons and site counts, then shows only
the selected category's cards. Details return to that category; Back to
categories returns to the chooser. The native client has no version footer.
The details view includes apps for the current platform and sanitized usage
instructions. The client hides internal sites unless a local interface matches
the manifest's configured or default home-network CIDRs. This is a presentation
hint, not authorization; see [Digital Fortress manifest](README.md#digital-fortress-manifest).

Session, token, and cache logic lives in the Tauri-free `digital-fortress-session` crate,
and the UI helpers have Node unit tests:

```bash
cd DigitalFortress.Client/src-tauri
cargo test --locked -p digital-fortress-session
cd ..
npm run typecheck
node --test tests/onboarding.test.ts tests/sites.test.ts
```

The frontend and tests are TypeScript. `npm run typecheck` runs strict `tsc`
for the browser sources (`tsconfig.json`) and the Node tests and Vite config
(`tsconfig.node.json`). Node runs the tests directly with its built-in type
stripping, so they must use only erasable TypeScript syntax and `.ts` import
specifiers.

Release builds require HTTPS. To check a local HTTP Digital Fortress on a loopback
address, run a debug build with the development-only feature:

```bash
cd DigitalFortress.Client
npm run tauri -- dev --features dev-http-loopback
```

All targets need Node.js 22.12+ (or 20.19+), npm, and Rust/Cargo via rustup.
Install host prerequisites from the
[Tauri v2 prerequisites](https://v2.tauri.app/start/prerequisites/), then run
from the repository root:

```bash
cd DigitalFortress.Client
npm ci
npm run tauri -- dev                     # desktop development
npm run tauri -- build --debug --no-bundle # desktop debug executable
npm run tauri -- build                   # release executable and bundles
```

| Target | Required toolchain | CI verification |
| --- | --- | --- |
| Linux x86_64 and ARM64 | GCC/build-essential, pkg-config, GTK 3 and WebKitGTK 4.1 development libraries, OpenSSL, Ayatana AppIndicator and librsvg development libraries, and patchelf | Builds a debug executable and release AppImage on matching Ubuntu 24.04 runners; runs window smoke and WebDriver tests under Xvfb. Release CI verifies AppImage architecture, launch, and desktop URL-scheme registration. |
| Windows x86_64 (AMD64) and ARM64 | Rust MSVC toolchain, Visual Studio C++ Build Tools with Windows SDK, Microsoft Edge WebView2 Evergreen Runtime and matching Edge WebDriver | Builds debug executables on Windows Server 2022 x64 and Windows 11 ARM64; checks window visibility and runs shared WebDriver tests. Release CI builds, installs, and launches an unsigned MSI on each matching architecture. |
| Android | JDK 17, Android SDK (platform, build-tools, platform-tools), Android NDK, and Rust Android targets | Builds an x86_64 debug APK and runs smoke/UI checks on an API 35 x86_64 emulator. ARM, x86, physical devices, releases, and signing are not covered. |

### Linux client checks

On Ubuntu/Debian, install the native packages with:

```bash
sudo apt-get update
sudo apt-get install build-essential pkg-config libwebkit2gtk-4.1-dev \
  libssl-dev libayatana-appindicator3-dev librsvg2-dev patchelf \
  xvfb xauth xdotool x11-utils webkit2gtk-driver
```

To reproduce CI on a native x86_64 or ARM64 host:

```bash
cd DigitalFortress.Client
npm ci
cargo install tauri-driver --version 2.1.0 --locked
npm run tauri -- build --debug --bundles appimage
xvfb-run -a npm run test:e2e
cd ..
xvfb-run -a bash DigitalFortress.Client/smoke-linux.sh
```

The smoke check waits up to 30 seconds for a visible `Digital Fortress` window belonging
to the debug executable, then verifies that both remain present for five
seconds. It cleans up the process and prints client output and the X11 window
tree on failure. The AppImage is created in
`DigitalFortress.Client/src-tauri/target/debug/bundle/appimage/` and uploaded by CI, but
is not run by the smoke check.

### Windows client checks

To reproduce on an interactive Windows desktop, install Node.js 24, Visual
Studio C++ Build Tools with Windows SDK, rustup, WebView2 Evergreen Runtime, and
the matching Edge WebDriver as `msedgedriver.exe` on `PATH`. Run the tests in a
non-elevated PowerShell 7 session: WebView2 150+ ignores WebDriver's debugging
arguments in elevated applications. CI runs the shared tests at medium
integrity using gsudo.

Run from the repository root (replace `x86_64-pc-windows-msvc` with
`aarch64-pc-windows-msvc` on ARM64):

```powershell
rustup toolchain install stable-x86_64-pc-windows-msvc --profile minimal
rustup default stable-x86_64-pc-windows-msvc
cargo install tauri-driver --version 2.1.0 --locked
npm ci --prefix DigitalFortress.Client
Push-Location DigitalFortress.Client
npm run tauri -- build --debug --no-bundle
$env:DIGITAL_FORTRESS_CLIENT_TEST_ADAPTER = './adapters/windows-tauri.ts'
npm run test:e2e
Pop-Location
./DigitalFortress.Client/smoke-windows.ps1
```

The `.exe` is `DigitalFortress.Client/src-tauri/target/debug/digitalfortressclient.exe`. The
smoke test checks the registered WebView2 runtime and waits up to 60 seconds
for the visible `Digital Fortress` window, then verifies it and the process for 10
seconds. CI uploads the debug executable, screenshot, window, and driver logs.
These checks do not cover Digital Fortress integration, authentication, installers,
release packaging, or signing.

### Android client checks

The Android workflow uses Ubuntu 24.04, JDK 17, SDK platform 37.0,
build-tools 37.0.0, NDK 27.3.13750724, and the `x86_64-linux-android` Rust
target. It builds a debug APK, installs it on an API 35 Google APIs x86_64
emulator, launches `app.swick.digitalfortress.client/.MainActivity`, and checks that the
same process stays in the foreground for 10 seconds without a recorded crash.
CI uploads a screenshot and activity/logcat diagnostics from
`DigitalFortress.Client/artifacts/`; failures also print diagnostics in the job log.

The shared tests then run against the installed app using Appium's UiAutomator2
driver for native visibility and screenshots. Since Android accessibility does
not reliably expose the HTML heading role, the heading assertion uses Chrome
DevTools Protocol against the debug APK's actual WebView DOM. It checks a
visible `main h1` through an adb forward to the app process, not a separate
browser. Appium and UiAutomator2 must be installed locally for reproduction;
their pinned versions require Node.js 22.22.2+ or 24.15.0+ (or 26+). The
uploaded debug APK is for inspection only; it is not a Digital Fortress connectivity,
release artifact, or signing test.

To reproduce on Linux, install Node.js and Rust as above, JDK 17, and the
Android SDK command-line tools. Set `JAVA_HOME` and `ANDROID_HOME`, add
`$ANDROID_HOME/cmdline-tools/latest/bin` and `$ANDROID_HOME/platform-tools` to
`PATH`, and accept the SDK licenses. Install the same packages and build the
APK:

```bash
sdkmanager "platform-tools" "platforms;android-37.0" "build-tools;37.0.0" \
  "ndk;27.3.13750724" "emulator" "system-images;android-35;google_apis;x86_64"
export NDK_HOME="$ANDROID_HOME/ndk/27.3.13750724"
rustup target add x86_64-linux-android
cd DigitalFortress.Client
npm ci
npm install --global appium@4.0.1
appium driver install uiautomator2@10.4.0
npm run tauri -- android init --ci --skip-targets-install
npm run tauri -- android build --ci --debug --apk --target x86_64
cd ..
echo no | avdmanager create avd -n digital-fortress-smoke \
  -k "system-images;android-35;google_apis;x86_64"
emulator -avd digital-fortress-smoke -no-window -gpu swiftshader_indirect -noaudio -no-boot-anim &
adb wait-for-device
until [ "$(adb shell getprop sys.boot_completed | tr -d '\r')" = 1 ]; do sleep 2; done
bash DigitalFortress.Client/scripts/android-smoke.sh install
bash DigitalFortress.Client/scripts/android-smoke.sh smoke
bash DigitalFortress.Client/scripts/android-smoke.sh ui
adb emu kill
```

Use a hardware-accelerated emulator (KVM on Linux) and add
`$ANDROID_HOME/emulator` to `PATH`. The smoke script clears logcat on the
selected device; use a dedicated emulator and ensure only one device is
connected. Android initialization generates `src-tauri/gen/android` locally;
it and `dist`, `node_modules`, Cargo's `target`, and generated bundles are not
committed. The native release workflow uses the separate distribution signing
configuration described below.

### Client test architecture

The shared tests in `DigitalFortress.Client/tests/client.test.ts` define the UI
assertions once. They use a small adapter contract (`launch`, `isVisible`,
`captureScreenshot`, `diagnostics`, and `cleanup`) selected with
`DIGITAL_FORTRESS_CLIENT_TEST_ADAPTER`. Each adapter exports `createAdapter()` returning
those async methods; `isVisible({ role, text })` checks exact visible text,
`captureScreenshot(file)` writes to the supplied path, and `diagnostics()`
returns a log string.

The Linux and Windows Tauri/WebDriver adapters drive the actual native webview.
The Android adapters run against the installed app. Selenium tests check the
placeholder heading and text; they do not test Digital Fortress connectivity,
authentication, release bundles, or installers. CI uploads screenshots and
diagnostic logs from `DigitalFortress.Client/artifacts/`, including when tests fail.

## CI and contribution checks

### Automatic Copilot code review

The intended policy is one automatic Copilot review per eligible pull request,
not on every push, with draft reviews disabled to avoid reviewing work in
progress. A draft is eligible when first marked ready for review. This is a
GitHub repository setting, not an Actions workflow; its activation and
verification require a repository owner or administrator and are still pending.

An administrator should:

1. Confirm the repository's plan supports branch rulesets (GitHub Free for
   public repositories; GitHub Pro, Team, or Enterprise Cloud for private
   repositories) and Copilot code review is available to the PR author.
   Copilot Free does not include code review; paid Copilot plans include it.
   For organization-provided Copilot, an organization owner must enable the
   **Copilot code review** policy and confirm licensing and billing settings,
   including any policy allowing reviews for members without a license.
2. In **Settings > Rulesets > Rulesets**, create an active branch ruleset
   targeting **Include all branches**. Under **Branch rules**, select
   **Automatically request Copilot code review**; leave **Review new pushes**
   and **Review draft pull requests** unchecked. Save the ruleset.
3. Open a new non-draft test PR targeting a covered branch, without manually
   assigning Copilot, and confirm that Copilot posts a review. For a meaningful
   ruleset test, disable the test author's personal automatic-review setting and
   check for other applicable rulesets. Record the test PR link and result in
   the issue. Verify the draft and new-push settings in GitHub as well.

These settings are not verified by the repository's CI. Personal settings and
other applicable rulesets can independently request draft or push reviews.
See GitHub's [code review configuration](https://docs.github.com/en/copilot/how-tos/copilot-on-github/set-up-copilot/configure-code-review),
[code review availability and billing](https://docs.github.com/en/copilot/concepts/agents/code-review),
and [ruleset permissions and availability](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/creating-rulesets-for-a-repository).

The workflows under `.github/workflows` run on pull requests to `main` and on
pushes to `main` or `v*` tags. The main build workflow's `server` job
restores, builds, and tests `DigitalFortress.slnx`; its `server-image` job
publishes and smoke-tests Native AOT containers on native Linux x64 and ARM64
runners without pushing; and its `release-checks` job lints the Helm chart and runs
`.github/scripts` tests; and its client jobs build/test the Linux and Windows
native clients on x86_64 and ARM64. The separate Android workflow builds and smoke-tests an x86_64 debug
APK. The native release workflow versions its desktop and Android artifacts
with MinVer. Successful pushes publish the Digital Fortress image to
`ghcr.io/twsouthwick/digital-fortress` and the Helm chart to
`oci://ghcr.io/twsouthwick/charts/digital-fortress`.

### Change-aware pull request checks

Pull requests run only the jobs their changed files can affect; pushes to
`main` and tags, and manual dispatch, always run every job. Each workflow's
`changes` job runs `.github/scripts/ci-scope.mjs select`, which classifies
every changed path (both sides of renames, and deletions) using the
change-to-job matrix in
[the build and delivery design](docs/intent/build-delivery/build-delivery-design.md#change-to-job-matrix).
Workflow, CI-script, shared build-configuration, unknown paths, or an
unavailable diff run everything. The selection is listed in each `changes`
job's summary. Documentation-only changes run no build jobs.

When you add a project, directory, or workflow job, update `RULES` or
`WORKFLOW_JOBS` in `ci-scope.mjs`, the design matrix, and
`ci-scope.test.mjs` together. Run the selector tests with
`node --test .github/scripts/ci-scope.test.mjs`. To preview a branch's
selection locally:

```bash
EVENT_NAME=pull_request BASE_SHA=$(git rev-parse origin/main) \
  HEAD_SHA=$(git rev-parse HEAD) GITHUB_OUTPUT=/dev/null \
  node .github/scripts/ci-scope.mjs select
```

Each workflow ends with an always-running `required` job that fails if change
detection fails, any job fails or is cancelled, a selected job is skipped, or
an unselected job runs. Branch protection should require only these checks
(names as shown on pull requests):

- `Build and publish / required`
- `Android debug smoke / required`
- `Native client release builds / required`

The repository's `main` ruleset is currently disabled. An administrator
enabling it should add these three as required status checks rather than
individual build jobs, which are skipped when not selected. The `publish` job
needs `server`, `server-image`, `release-checks`, and `required` and only runs
for a full selection on `main` or `v*` pushes.

Replaying the last 40 merges to `main` through the selector (using average
hosted job durations from recent runs) reduced estimated runner time from
about 57 to 41 minutes per PR (29%). Documentation-only PRs drop to about
2 minutes, web-only PRs to about 3, and chart-only PRs to about 4; client
and workflow changes still run the full client matrix.

### Publishing

Main builds publish the MinVer prerelease image tag and mutable `dev` tag.
Stable `vMAJOR.MINOR.PATCH` tags publish the exact MinVer image tag,
`MAJOR.MINOR`, `MAJOR`, and `latest`; main and prerelease tags never move
stable aliases. The chart version and `appVersion` match MinVer, and its image
defaults to `appVersion` unless `image.tag` is overridden. Published container
images use one OCI index for `linux/amd64` and `linux/arm64`. Publishing uses
the workflow's `GITHUB_TOKEN` with package-write permission. Existing GHCR
packages must grant this repository's Actions workflow access. New packages
are private by default; pulling them requires registry credentials unless
their visibility is changed.

The server is published as a Native AOT binary in the .NET 11 Ubuntu Resolute
chiseled-extra `runtime-deps` image from MCR. CI compiles each architecture on
its matching native runner, rejects unreviewed trim/AOT warnings, starts each
archive, and verifies liveness, a Blazor static asset, and the manifest's
anonymous 401 challenge before upload. This requires access to MCR and its blob
storage. Actual GHCR image and Helm chart pushes run only on successful main
or stable-tag pushes; pull requests cannot validate GHCR package permissions
or pushes.

The independent `Native client release builds` workflow runs on main pushes,
stable version tags, pull requests, and manual dispatch. It builds release
AppImages on native Linux x86_64 and ARM64 runners and unsigned MSI installers
on native Windows x86_64 and ARM64 runners. The MSI uses Tauri's WebView2
download bootstrapper; it needs an internet connection if WebView2 is absent.
WiX uses the numeric `major.minor.patch` version in MSI metadata; the installed
app and published release keep the full MinVer version.
On push events, it also
builds one signed Android APK containing `arm64-v8a` and `x86_64`; CI inspects
both native libraries and smoke-tests the signed APK on an API 35 x86_64
emulator. It does not test on a physical device or claim arm64 device
validation. Release artifacts include SHA-256 checksums and commit, run,
attempt, version, architecture, and toolchain provenance. Desktop packages
remain unsigned.

The Android release job requires these repository Actions secrets:
`ANDROID_KEYSTORE_BASE64` (base64-encoded keystore),
`ANDROID_KEYSTORE_PASSWORD`, and `ANDROID_KEY_ALIAS`. The key password is the
same as the keystore password. The workflow writes temporary signing
configuration under the generated Android project and does not upload the
keystore or properties file.

The workflow pins Node and Rust versions, uses `npm ci` and Cargo's locked
dependencies, and sets `SOURCE_DATE_EPOCH` from the commit. Artifacts include
SHA-256 checksums and commit/toolchain provenance. Hosted runner images,
system packages, Android/Gradle dependencies and packaging tools can change, so
bit-for-bit identical rebuilds are not guaranteed.

### Native release publication

The `Publish native release` workflow reacts to completion of the main build,
Android debug smoke, and native release workflows. For a `main` push it creates
an immutable prerelease tagged with the bare MinVer version; for a stable
`vMAJOR.MINOR.PATCH` tag it creates an immutable GitHub Release. Each
publication waits until all three matching runs for the same commit have
succeeded. Pull requests, manual runs, and non-stable tags do not publish. Only
the publisher receives release-write permissions.

New release titles exactly match the verified artifacts' MinVer version,
including any prerelease suffix. Bare prerelease tags do not match MinVer's
`v` tag prefix and therefore do not affect subsequent version calculations.
The existing rolling `dev` release is left unchanged; the `dev` container tag
continues to move on main builds. The [Releases page](https://github.com/twsouthwick/portal/releases)
contains the versioned prereleases and stable releases. GitHub reserves its
**Latest** label for stable releases. Release notes link to the named
verification runs. Downloads include their MinVer version and a
`b<run-number>.<attempt>` suffix; for example, `b67.1` identifies native
workflow run number 67, attempt 1. Provenance identifies the full commit,
native run ID, attempt, original artifacts, and toolchain details. `SHA256SUMS`
covers all four desktop assets and the Android APK. These checksums and
provenance are generated by CI, not independently signed attestations.

Linux x86_64/ARM64 AppImages are smoke-tested on Ubuntu 24.04; they require a
compatible Linux desktop, `xdg-utils` for URL registration, and AppImage/FUSE
support (or extraction). Windows x86_64/ARM64 MSI installers are installed and
launched on matching runners. They are unsigned and can trigger SmartScreen
warnings. The WebView2 bootstrapper
downloads the runtime if it is not already installed. Flatpak and desktop
auto-updates are not provided.
The native client can check and save a Digital Fortress address, but cannot yet sign in
or load the site catalog. Android's x86_64 ABI is emulator-tested; arm64 is
included and architecture-checked but not device-tested. Upgrade compatibility
and physical-device testing remain unverified.

Publishers serialize per source revision and ref without cancelling a running
publisher; different revisions may publish concurrently. GitHub permits up to
100 pending runs per concurrency group. A release is uploaded as a draft and
published only after all assets are present and the verification runs are
rechecked. A published release is never replaced, including when a version is
rebuilt. An interrupted draft is retried only for the same native run and
attempt; a conflicting tag target, release channel, or draft from a different
run or attempt fails closed. Inspect and manually remove a conflicting draft
before retrying. Existing draft assets must match the freshly prepared files'
GitHub-reported SHA-256 digests; unexpected or mismatched assets require
manual inspection and cleanup. Do not manually publish or edit a draft or
rerun verification while a publisher is running: GitHub's release and
workflow APIs do not provide an atomic transaction across those operations.
Rerun **all** native jobs, not just failed jobs, to produce every artifact from
one attempt; rerun a completed verification workflow to retrigger the
publisher. Recovery requires the original workflow artifacts, which expire
according to repository retention settings. If they have expired, remove any
matching draft after inspection and rerun all native jobs. Failed or pending
verification does not publish; a later successful rerun triggers another
check.

For changes, run the focused checks for the affected project and the solution
build/tests. Native client changes should also be checked with the relevant
platform smoke and end-to-end tests where that platform is available. Generated
output such as `node_modules`, `DigitalFortress.Web/wwwroot/dist`, client build output,
and Android generated files should not be committed.
