---
parent: high-level-design
prefix: CLIENT
---
# Native Client

## Context and Design Philosophy

`DigitalFortress.Client` is a Tauri v2 desktop/mobile shell with a Vite-served static
frontend. The UI provides Digital Fortress-branded onboarding, browser sign-in,
and an authenticated catalog. URL checking and origin storage are backed by the
Tauri-free `digital-fortress-onboarding` crate; authentication and manifest
caching are backed by `digital-fortress-session`.

## Shell and Build Configuration

### Offline apps (owner-approved 2026-11-30)

The shared Android, Windows, and Linux UI retains offline apps with muted/grayscale
cards and visible `Offline` badges. Details and usage guides remain accessible;
Open site, embedded Open in app, and app-protocol launches are disabled while
offline. Usage-guide links and store destinations remain accessible. The host
also rejects embedded opening for an offline site in its active manifest.

The DTO/cache preserves additive boolean `isAvailable`, defaulting to true for
older responses and caches; invalid non-boolean values reject the manifest.
The existing global stale/offline refresh status is separate from individual
app availability. No new health probes are added.

A keyboard-operable `Hide offline apps` switch is off initially and uses the
account-backed preference described below. It appears on the catalog Settings page,
with a switch, surface, border, and focus indicator matching the native
light/dark theme. Settings fits narrow screens without horizontal overflow.
It filters category counts, membership, and cards
alongside internal-network visibility. It stays accessible in empty states and
details; filtering away the current site/category returns to a valid navigation
destination using existing history/focus handling. A failed save remains
visibly unsaved, and disconnected settings are read-only.

Tauri config defines the window, frontend build/dev commands, content security
policy, bundle icons, and mobile entry point. Desktop and Android build/test
automation lives in the GitHub workflows. The shared E2E assertions use
platform adapters for desktop WebDriver and Android UI/WebView inspection.

## Current Boundary

The client uses the existing public-client authentication and manifest APIs;
it does not change server provider registration. LAN discovery remains separate
work. The implemented authentication flow is not evidence of validated
Authelia or native-platform interoperability.

## Server-backed User Profile (issue #93)

The authenticated client fetches its account-private profile from the
Digital Fortress profile API. It does not read or write Kubernetes resources.
The profile's server-returned immutable instance ID, Digital Fortress origin,
validated issuer, and validated subject scope the cached profile; the client
never substitutes email or display name for account identity. The profile is
cached separately from the managed manifest as encrypted data under a
distinct account key protected by the existing credential store, with the
profile ETag and refresh timestamp. A separate key keeps the profile readable
when CLIENT-082 rotates the manifest key; an instance change rotates the
profile key.
Profile cache writes are atomic and are accepted only when account and
instance metadata match the active session.

On startup or refresh, the client can show its last successfully saved
profile while disconnected or while the profile API is unavailable. That view
is read-only: creating, editing, removing personal sites, or changing shared
preferences requires a successful conditional server write using the current
ETag. A write failure remains visible and must not be reported as saved.
Profile-cache failure does not invalidate the managed manifest cache, and a
managed-catalog synchronization failure does not invalidate a valid profile.
Profile refresh and invalidation are independent of manifest-cache invalidation,
including the existing manifest-key rotation fallback under CLIENT-082.
The profile's server-provided `hideOfflineApps` value overrides the old local
switch value, including explicit `false`.

The native client presents personal sites alongside managed sites without
merging their identity or permissions. Personal sites use the existing
first-seen category ordering and `Other` for uncategorized entries. HTTPS
personal sites can use the existing isolated embedded browser; HTTP personal
sites open externally. Personal entries do not have managed usage guides,
app protocols, or protected content. Personal and managed sites whose
category labels match exactly, including case, share a group; case variants
remain distinct to preserve current behavior.
For embedded opening, the Rust host resolves the requested personal UUID from
the active, validated profile and checks its HTTPS URL. It does not trust a
URL supplied by the UI. Sign-out, account changes, and profile replacement
clear or replace the active profile used for embedded-site resolution.

The optional icon is a Bootstrap Icons CSS class: `bi` followed by one
`bi-[a-z0-9-]+` token. The client applies the same token validation and
fallback-to-globe behavior as its existing manifest icon renderer; it does not
accept arbitrary remote asset URLs or arbitrary CSS classes.

If the native local store contains the legacy `hideOfflineApps` key, it may
be submitted only as the approved one-time migration; the server determines
whether an explicit value or reset requires a safe skip. The migration is
attempted at most once per local store and is not reused after an account or
instance switch. The old value remains
available until import or safe skip is confirmed; an uncertain result is
retried idempotently using a persisted migration ID only for the original
account and instance through
`POST /api/profile/migrations/hide-offline-apps`. After confirmed import or
safe skip, the client removes the legacy key and records a terminal local
migration marker. Switching account or instance while a request is pending
abandons the local migration, so the value is never sent to the new account.
The client stores migration state separately from credentials.

### Account-backed Hide offline apps (issue #100)

The Rust session boundary loads the complete profile on startup and manual
Refresh, and performs the conditional preference PATCH and migration POST
with its validated bearer token. The WebView receives the preference and personal sites,
an opaque scope identifier, freshness and error state; it never receives a
token or chooses an account, profile ETag, or server instance. Existing
onboarding origin, credentials, manifest cache, and Browse sites preference
remain device-local.

The first successful profile read establishes the server instance and allows
the WebView to claim the legacy key. The key predates account and instance
scoping and may have been left by another user; the owner chose automatic
import despite that ambiguity. The WebView persists a UUID, original boolean,
opaque account/instance scope, and pending or terminal state before asking
Rust to migrate. The server decides whether to import or skip. A stale
precondition causes one refetch and retry with the same UUID; uncertain
failures retain the journal and legacy value for a later retry. A confirmed
result is recorded before removing the old key. Cleanup retains a legacy key
that changed or no longer matches the recorded scope. An account or instance
switch abandons a pending claim without sending it to the new scope.

The switch displays the last saved value as stale when the profile cannot be
refreshed and cannot be changed while disconnected. Saves use the latest
strong ETag; a conflict refetches the profile but requires an explicit retry.
Failed saves keep their draft and show the last saved value separately.
Profile authentication failures expose the existing header sign-in action
even when the catalog remains up to date. Reauthentication retains a
same-scope draft for explicit retry rather than saving it automatically.
Profile errors, unavailable secure storage, and migration failures are visible.
Without a protected credential-store key the profile stays in memory only.
Account/instance changes and sign-out isolate profile state and reject late
results; a refresh does not silently discard a same-scope unsaved draft.

Startup and manual Refresh still read the profile explicitly. Open sessions
also follow the account-scoped profile stream described below.

### Live profile subscription (issue #130)

While an account session is active, the Rust host maintains one
authenticated `GET /api/profile/changes` subscription beside, and independent
of, the managed-catalog subscription. It reuses the catalog stream's bounded
incremental parser, Authorization-header bearer token, header timeout, bounded
backoff, single token refresh after a `401`, and session generation guard.
Notification payloads carry no profile data and are never trusted as such.

On connect, reconnect, and each `changed` notification the host re-reads the
complete profile through the existing validated read, commits it to the
separate profile cache, and publishes the resulting `ProfileView` as a
`profile-view` event. Notifications in a burst coalesce from the first pending
notification. The stream is not read while a re-read runs, so a notification
that arrives during a read is processed afterwards and causes another read.
Profile views use the same monotonic revision sequence as command responses,
so the frontend discards a delayed command response or push that a newer view
superseded.

A profile `unavailable` event means that notification delivery cannot be
guaranteed; it does not mean the profile is invalid. Unlike the catalog
stream, it therefore keeps the current profile, its cache, and the managed
catalog unchanged and reports the profile connection as reconnecting through a
`profile-connection` event. It then closes the stream, because a stream that
cannot guarantee delivery would otherwise keep the profile unrefreshed while
heartbeats continue. A `503`, disconnect, or failed read does the same and
reconnects with bounded backoff, which keeps growing while each new
connection's initial read fails; the next successful connect re-reads and
reports the profile connection as connected. When the refreshed token is also
rejected, or no refresh credential remains, the host publishes a
sign-in-required profile view that keeps the last valid profile visible and
stops only the profile subscription; the catalog stream decides catalog state
independently. Sign-out, origin change, account replacement, and shutdown
stop both subscriptions, and the generation guard rejects late events and
reads.

Every profile view carries the host session generation it was built from. The
frontend applies a pushed profile view only for the current account epoch,
when its revision is newer, and when its session generation matches the view
already loaded by a command in that epoch, so an event queued before sign-in
replaced the account is discarded. It updates the preference and the composed
personal sites in place, keeps same-scope unsaved preference and personal-site
input, and lets the existing navigation reconciliation return to the nearest
still-visible parent when a removed site was selected. An edited site deleted
elsewhere keeps its draft; the existing conflict handling requires an explicit
retry. Because a pushed view advances the host's cached profile validator,
an edited personal site's draft records the saved site it started from and
sends it with the save; the host reports a conflict without writing when the
cached site differs, and the draft then adopts the current version so a
second explicit save can proceed. A save or legacy-migration response that a
newer pushed view supersedes still applies its outcome: a confirmed save
clears its draft, a confirmed migration completes its journal, and a failure
or conflict stays with the draft it belongs to until that draft is saved or
discarded, so later pushed views cannot clear the explanation. Embedded and external personal-site
launches continue to resolve only against the Rust host's current profile.
While the profile connection is reconnecting, Settings states that personal
customizations may not update automatically.

### Personal-site management (issue #95)

The trusted WebView receives the validated profile's personal-site map alongside
the existing preference, opaque scope, freshness and error state. Presentation
composes managed entries first and personal entries second, using `managed:<id>`
and `personal:<uuid>` identities. The encrypted manifest remains exactly the
server-returned managed catalog. Personal sites carry a Personal badge and no
availability selector, roles, app links or usage instructions.

Personal sites appear only in the existing catalog category and site views;
the catalog has no separate Personal sites section or editing controls. The
Settings page contains a Personal sites manager, including Add site, a list of
personal sites with Edit and Delete actions, a labeled editor for name,
absolute HTTP(S) URL, optional description, Bootstrap icon and
comma-separated categories, and explicit deletion confirmation. Errors retain
the same-scope draft, including across manual refresh, while account/instance
changes and sign-out discard it. Offline saved entries remain launchable, but
mutation controls are read-only.

Rust validates editable fields before submitting POST creation or a site-scoped
merge PATCH for editing/deletion. It chooses the active bearer token and current
strong ETag. Creation validates the server-issued UUID and normalized fields,
then inserts that entry into the preceding profile with the returned ETag before
updating the shared cache.
Conflicts and missing sites refresh the profile without retrying the mutation;
uncertain saves are never automatically replayed. All successful mutations share
the profile snapshot and ETag with the preference UI.

Both browser and embedded launch commands resolve source-qualified identities
against the active validated profile or authorized managed manifest. Personal
HTTP and HTTPS URLs may open externally; embedded URLs remain HTTPS-only with
the existing credential checks, isolated webview and origin restrictions.
Managed unavailable entries remain unlaunchable. Legacy unqualified managed
host IDs remain accepted for existing callers, but the composed UI uses qualified
IDs, so a managed ID cannot shadow a personal entry.

## Manual Digital Fortress URL Onboarding (issue #15)

### One-action connection (owner-approved 2026-11-30)

This design supersedes the separate check, save confirmation, and sign-in
steps described in the historical onboarding and presentation sections below.
The owner approved checking after Connect, rather than while typing, and
automatically continuing even when discovery resolves to a different origin.

The initial screen is one compact, centered form with the existing header
brand. It keeps `Add your Digital Fortress`, the labeled
address field, one `Connect` primary action, and one helper line:
`Connect to open sign-in in your browser.` The separate marketing introduction,
large illustration, save-confirmation panel, saved-address summary, and
password notice are removed. Existing light/dark themes, keyboard focus,
320 CSS pixel layout support, scrolling, and bottom safe areas remain.

Connect explicitly authorizes checking and saving the resulting origin and
starting browser sign-in. It runs the existing asynchronous Rust discovery
and manifest probe without blocking the UI or starting a persistent background
process. Progress and actionable failures appear in the existing live status
region only when needed. The resolved origin is displayed before the
automatic handoff to browser sign-in, including when it differs from the
entered alias; no additional confirmation is required. Reachability is not
described as verified identity or authentication.

Only the current successful check can proceed to storage and login. Editing
the address while checking invalidates that attempt; repeated submissions do
not start overlapping connect operations. During saving and handoff, the
address and Connect action are disabled so that a saved origin cannot be
mistaken for a newer edit. A check or save failure stays on onboarding with
an error and allows retry, without starting login.

When returning from Change address during a check, platform Back invalidates
that attempt before restoring the previous screen. A late check result must
not save or start sign-in. During saving and handoff, platform Back keeps the
address flow active until the existing sign-in view takes over; it cannot
restore the prior screen while the selected origin is being changed.

After saving, the existing signed-in UI starts the existing system-browser
OIDC flow automatically, with no second Sign in click. Its cancellation,
timeout, error presentation, and retry controls remain available. This
automatic sign-in applies only to Connect, not ordinary startup, which keeps
the saved-session restoration and cached-catalog behavior in CLIENT-067–069.
Authentication and server-side authorization policies do not change.

The following issue #15 sections record the original multi-step flow. The
one-action design above supersedes their separate save and sign-in actions.

**[issue #15 acceptance criteria; authentication originally deferred]** When Digital Fortress
discovery is unavailable or the user is remote, the user enters the existing
Digital Fortress's address manually. The client treats that address as untrusted input
from the first keystroke to the saved configuration.

**Normalization.** Input is trimmed; text without `://` is treated as
`https://`. The result must be an origin: scheme, host, and optional
non-default port, with no user information, path other than `/`, query, or
fragment. The serialized origin lowercases the host, applies IDNA, and omits a
default port. HTTPS is required. Only a debug build compiled with the
`dev-http-loopback` Cargo feature also accepts `http` for `localhost`,
`127.0.0.0/8`, or `::1`; release builds ignore the feature.

**Connection check.** After the optional discovery step described below, the
Rust host, not the WebView, sends one `GET {origin}/api/manifest`, the
documented manifest endpoint (AUTH-008). It sends no credentials or cookies,
follows no redirects, and times out after ten seconds. Certificates are
validated normally against the platform trust store
plus the Mozilla root set; there is no option to bypass validation. Android
does not yet read user-installed CAs, so a private CA is currently
unsupported there. An unauthenticated Digital Fortress answers `401` with a `Bearer`
challenge; the client reports this as "Digital Fortress found; sign-in required". A
`2xx` response is reported as reachable. Other outcomes are distinct errors:
TLS (certificate or handshake), network (DNS or connection), timeout,
authentication (`401` without a bearer challenge, `403`, or `407`, typically
from a proxy), redirect (not followed; often a forward-auth proxy), and
unexpected response. A found endpoint shows reachability, not Digital Fortress identity
or trustworthiness.

**Confirmation and storage.** Only the most recent successfully checked
origin can be saved, and only after the user explicitly confirms it. Each new
check supersedes earlier checks; a probe result updates the pending origin only
if its check is still current. The Rust host keeps that pending origin in memory
and rejects a save request for any other value. The saved file `digital-fortress.json` in
the application configuration directory contains only the origin; it is
revalidated when loaded and carries no trust or authentication state. The UI
labels a saved origin as not yet verified or signed in.

**Authentication.** Criterion 4 depends on the native public-client flow
below, which has not been validated against Authelia or the target platforms.
This change therefore performs no sign-in, sends no tokens, and does not claim
a verified connection. Sign-in is added once that validation is complete.

### Onboarding presentation

**[owner-approved 2026-11-28]** Replace the placeholder page with a
responsive, branded onboarding screen. Its original dark palette and
blue-violet motif are superseded by the visual identity below. On wider
screens, the introduction and connection form sit beside one another; on
narrow screens, they stack without horizontal scrolling.

**[owner-selected 2026-11-28]** The screen uses Digital Fortress as its
user-facing name. This changes presentation copy, not the Digital Fortress service
interfaces or the native package identity. Native validation and saved-address
errors use the same name while retaining actionable error details.

The form keeps the labeled Digital Fortress URL, connection check, outcome messages,
explicit save confirmation, and saved-address status. It explains that a
reachable endpoint is not a verified identity and that saving does not sign
the user in. Editing the address clears the previous result and hides its
confirmation. Controls remain keyboard accessible, have visible focus, and
provide readable status announcements. The screen uses local assets and system
fonts and does not introduce authentication or change the URL-checking and
storage behavior.

### Visual identity (owner-selected 2026-11-29, updated 2026-11-30)

**[owner-selected 2026-11-29]** A "playful fortress" identity supersedes the
2026-11-28 palette and digital fortress motif. The 2026-11-30 one-action
connection design supersedes the onboarding layout, illustration, and copy
below; the header mark, packaged icon, and catalog styling remain, with the
theme updated as described below.

**[owner-selected 2026-11-30]** Align the native app with the web Digital
Fortress's Fluent styling while keeping system light/dark selection and colored
category tiles. Apply the theme to onboarding, sign-in, catalog, and the
app-owned embedded navigation frame on desktop and Android, not to remote
site content. Preserve the shared concentric-walls mark and navigation behavior.

- **Theme.** The client follows the system light/dark preference
  (`prefers-color-scheme`). Both themes use Fluent-style neutral surfaces,
  blue primary actions, links, and focus indicators, and restrained control
  and card corner radii. Body text and controls meet WCAG AA contrast in both
  themes. There are no decorative gradients, glows, or blurred backdrops.
- **Mark and app icon.** **[owner-selected 2026-11-30]** One abstract
  "concentric walls" mark replaces the 2026-11-29 castle mark. It is a
  rounded paper tile (`#f6f1e9`) containing a solid charcoal (`#25211c`)
  outer wall with a gate gap at the bottom center, a solid charcoal keep, and
  a red (`#e0533f`) core. It uses solid fills at every size and the same
  paper tile in light and dark themes. It is the in-app brand and the
  packaged app icon on Linux, Windows, and Android. One checked-in SVG
  (`src-tauri/icon-source/app-icon.svg`) is the source for every bundled icon
  size and for the web service's icons (UX-014). Onboarding keeps its sky,
  hill, cloud, and spark scene but shows the mark's walls, keep, and core in
  place of the castle.
- **Copy.** Headings and helper text are short and friendly. There are no
  all-caps eyebrows or slogans. The `Add your Digital Fortress` heading and
  the safety explanations stay: a reachable endpoint is not a verified
  identity, and saving does not sign the user in.
- **Catalog.** Each category tile has its own color. Colors come from a fixed
  palette by display order and repeat after the palette ends. A tile shows the
  category name, a site count, and the icons of up to three of its sites.
  Site cards are flat tiles that use their category's color.
- **Actions.** Each view has one primary action. In details, Open site is
  primary and Open in app is secondary. Back actions are compact text buttons
  with rounded focus rings.
- **Small screens.** At narrow widths, header content and actions wrap as
  needed. CLIENT-027 and CLIENT-086 still apply.

### Settings and versions (owner-approved 2026-11-30)

**[owner-approved 2026-11-30]** This supersedes the 2026-11-28 version
footer: the client has no footer. While a catalog is displayed, the header
offers a labeled gear (`bi-gear`) Settings button; onboarding, bootstrap, and
sign-in screens do not show it. Settings replaces the catalog content below
the header and contains, in order (with Back in the header row, see Tab
overview): the connected Digital
Fortress address; the refresh status with a Refresh button; the Hide offline
apps switch; the Browse sites choice (see Adaptive category browsing); Sign
out; and the native app version labeled `App:` (the Tauri
package version through a host command, MinVer in release builds per
CLIENT-007, `0.1.0` locally) and the website version labeled `Website:`,
omitted when unavailable.

Back and platform Back leave Settings for the catalog view that was open
(categories, a category, or site details) and return focus to the gear,
using the same-document history handling as other steps. Signing out from
Settings leaves it for the sign-in panel. Refresh results and live updates
while Settings is open update its status and the catalog beneath. Settings
uses the shared theme, keyboard focus, and 320 CSS pixel layout support, and
the scrolling content respects Android bottom safe-area insets.

The Rust host reads the website version from the `Digital-Fortress-Version` header
(AUTH-023) of the existing `/api/manifest` probe, so no additional request is
made during a check. The header is untrusted: the host accepts it only if it
is 1–64 characters drawn from ASCII letters, digits, `.`, `+`, and `-`, and
otherwise treats it as absent. The website version is shown only after a
check finds the Digital Fortress; editing the address or a failed check clears it.

On startup with a saved origin, the host probes that saved origin's
`/api/manifest` once with the CLIENT-010 rules and without well-known
discovery. If the probe finds the Digital Fortress, Settings shows its version;
otherwise Settings silently omits the website version and the saved origin,
status message, and confirmation state are unchanged. The startup probe does
not authenticate or establish trust.

## Well-known Digital Fortress Discovery (issue #16)

**[owner-approved design; issue #16]** Each entered address remains an
untrusted origin, normalized under the existing HTTPS and development-loopback
policy. As an optional initial discovery step, the host sends an
unauthenticated `GET` to
`{entered-origin}/.well-known/digital-fortress/manifest.json`, without cookies
or redirects and with normal certificate validation. The document is JSON:

```json
{"origin":"https://digital-fortress.example.com"}
```

On `200`, `origin` is a required absolute origin and is validated with the same
scheme, host, port, userinfo, path, query, and fragment rules as manual entry.
Other document fields are ignored and do not grant trust or authorization.
The client limits the response body to 8 KiB and reports malformed,
missing-field, oversized, or invalid-origin documents as errors.

On `404` or `302`, the client checks the entered origin directly as before,
without following the redirect. This preserves direct entry when an absent
document triggers the Digital Fortress's authentication redirect. Other discovery
errors, including other redirects, TLS failures, timeouts, authentication
challenges, and unexpected responses, are reported and do not silently fall
back. Discovery and the subsequent manifest probe each use the existing
ten-second request timeout. The client does not recursively discover the
document's target.

For either a discovered or direct origin, the existing `/api/manifest` probe
determines reachability. Only a successful current check can publish the final
origin for explicit user confirmation and storage; the UI displays that
origin and does not describe it as verified or authenticated. Neither request
sends credentials or cookies. Discovery may name a different HTTPS origin,
but a certificate and the document do not prove Digital Fortress identity.

The document is supplied externally; DigitalFortress.Web does not serve it. An alias
host must serve the document at the well-known path; an alias that redirects
that path must be configured with an exception. DNS-SD/mDNS and following
redirects are outside this design.

## Approved Release Packaging

The client release follows the build-delivery channels: successful `main`
builds create a prerelease for each MinVer version, while stable
`vMAJOR.MINOR.PATCH` tags create immutable GitHub Releases. Each channel
includes Linux AppImages and Windows MSI installers for x86_64 and ARM64,
plus one signed Android APK. The application version shown in release
artifacts follows MinVer; stable tags use the corresponding stable version.

The Android APK contains both `arm64-v8a` and `x86_64` native libraries and is
signed with the repository's `ANDROID_KEYSTORE_BASE64`,
`ANDROID_KEYSTORE_PASSWORD`, and `ANDROID_KEY_ALIAS` secrets. The key password
equals the keystore password. CI verifies the APK's ABI entries and native
library architecture; x86_64 continues to run on the API 35 emulator. The
arm64 ABI is not run on a device, and release notes must state this limitation.
The Android version name follows MinVer, while the native workflow's run
number supplies a monotonically increasing version code for APK upgrades.

Windows MSI packages remain unsigned for now; document possible SmartScreen
warnings and use Tauri's `downloadBootstrapper` WebView2 mode. Build MSI
packages on matching Windows x86_64 and ARM64 runners; do not claim Linux-hosted
MSI cross-compilation. Linux AppImage is the supported Linux package; Flatpak
is deferred. Register `digital-fortress://` for Windows and Linux desktop
packages. Opening a registered link only launches the app; the URL payload is
not processed. Verify package installation and launch per shipped desktop
architecture. Desktop auto-updates are out of scope; users download releases
manually from GitHub.

Android APK delivery is direct from GitHub Releases rather than an
F-Droid-compatible repository. An in-app update prompt directs users to the
release/download flow, and installation remains user-initiated; silent updates
are not promised. Stable releases are the default update channel; prereleases
are opt-in. On launch, Android checks GitHub Releases for a newer release in
the selected channel and prompts the user to open its download flow; installing
the APK remains user-initiated.

## Proposed Native Authentication

**[owner-selected 2026-11-27; not yet validated]** A separate public OIDC
client using the system browser and authorization-code flow with PKCE S256 is
selected over a Digital Fortress-mediated session. The first Digital Fortress API to use it is the
client manifest endpoint (`GET /api/manifest`, issue #7), designed in the
identity-and-access LLD. The endpoint accepts signed JWT access tokens with
the configured `Oidc:ApiAudience` (default `digital-fortress-api`) and maps trusted
`groups` claims to roles. A native application cannot protect the confidential
`digital-fortress-web` client secret. DigitalFortress.Web uses its own `/signin-oidc` callback
and `digital-fortress.session` cookie and saves no OIDC tokens. The manifest API has a
separate bearer-token policy; the native client's sign-in and API integration
are not implemented. The system browser, Tauri WebView, and other apps cannot
be assumed to share cookies. The native client would not collect passwords or
store credentials in plaintext.

This choice depends on proving that the actual Authelia deployment supports a
separate public client, the platform redirects, and suitable access-token
audience and group claims. DigitalFortress.Web validates the issuer, signature,
expiry, and API audience, and applies the relevant role authorization. An ID
token is not an API access token and has a different audience.
Requests would use a configured trusted HTTPS issuer and API endpoint, not
destinations supplied by a callback. If these prerequisites cannot be met,
reconsider a Digital Fortress-mediated session/API flow with the owner rather than
assuming the web cookie is usable. The API and server authorization belong
to the identity-and-access boundary; do not cascade changes there without
owner direction.

### Callback and session proposal

The proposed transaction uses a fresh verifier, unpredictable state, and an
OIDC nonce, with the pending transaction held in memory and consumed once.
The owner selected (2026-11-28) a fixed loopback listener on Windows and
Linux and the custom scheme `digital-fortress:/oidc-callback` on Android; see
[Implementation choices](#implementation-choices-issue-12). Custom schemes can
be claimed by other apps and cannot establish callback authenticity; PKCE,
state, and nonce bound the consequence to a failed sign-in. Validation needs to
cover unexpected or malformed redirects, state, issuer and nonce, replay,
expiry, cancellation, errors and restart; neither codes nor verifiers may be
sent to an untrusted endpoint.

The proposed storage boundary keeps access tokens in memory where practical
and persists refresh tokens only if needed: Android Keystore-backed encrypted
storage, Windows protected credential storage, or Linux Secret Service with an
unlocked keyring. Unavailable secure storage would require sign-in again or a
closed failure. WebView localStorage, plaintext files, logs, and crash reports
are not credential stores. HTTPS protects transport; diagnostic evidence must
not expose codes, tokens, cookies, state, or verifiers. PKCE mitigates code
interception but does not protect an active session from a compromised process
or unlocked device.

The proposed native logout clears in-memory and secure credentials and revokes
refresh tokens where supported. It does not imply browser, Authelia, or other
app logout unless separately performed and verified. DigitalFortress.Web currently
clears only its own cookie and leaves the identity-provider session active.

### Validation evidence needed

No native authentication or Authelia interoperability has been validated by
the current smoke tests. The local Aspire topology uses Keycloak, not Authelia.
The following checks are **not run**. Use a disposable account and a real
Authelia instance with a separate public client, and record the app revision,
OS/device and browser versions, Authelia version, non-secret registration
details, redirect URI, observed result, and sanitized evidence. Do not record
credentials, tokens, or authorization codes.

| Target | Proposed platform checks | Status |
|---|---|---|
| Linux x86_64 and ARM64 | System browser and loopback callback on each architecture, port registration, and competing listener/handler. | Not run |
| Windows x86_64 and ARM64 | System browser and loopback callback on each architecture, port registration, app activation, and competing listener/handler. | Not run |
| Android | System browser and verified HTTPS app link on an API 35 x86_64 emulator and physical ARM device; cold and running app, link verification, and unverified or competing handler. | Not run |

On each target, validate fresh and SSO sign-in, PKCE S256, redirect matching,
state and nonce failures, replay and unsolicited callbacks, cancellation,
denial, timeout, and restart. Once a compatible API exists, validate token
signature, issuer, expiry, audience, type and groups, unauthorized-group
denial, expiry and refresh, storage failure, and logout followed by a
protected request and renewed sign-in. Record whether browser SSO remains
active and whether revocation or provider logout actually succeeds. Verify
that browser sign-in does not automatically give the WebView or another app a
Digital Fortress session. Keycloak and mock OIDC tests do not establish Authelia or
platform compatibility.

### Authenticated startup and manifest cache (issue #12)

#### Bootstrap presentation (owner-approved 2026-11-29)

The shared native frontend initially displays a centered
`Opening your Digital Fortress...` status in the existing themed shell, with
the brand header unchanged. Onboarding and the digital fortress view are
hidden in the initial HTML, before JavaScript or host calls complete.
The bootstrap stays visible while the saved origin and local session are
loaded. A restored account's cached catalog replaces it immediately, without
waiting for network checks or manifest refresh and without a minimum splash
duration. A resolved signed-out session shows sign-in; no saved origin shows
onboarding. Saved-origin and session-loading errors leave the bootstrap and
remain visible on the appropriate address or sign-in screen.

This is native UI presentation, including Android, not an Android launch-theme
or plugin change. Authentication, encrypted storage, refresh, and category
navigation behavior are unchanged. Onboarding is also the fallback when the
frontend runs without a native host.

**Design draft for owner review.** This extends the owner-selected public OIDC
client flow above; it does not change DigitalFortress.Web authentication or the
bearer-only manifest endpoint.

Before sign-in, the client fetches non-secret OIDC configuration from the
selected Digital Fortress origin at `GET /.well-known/digital-fortress-native-oidc`. The response
supplies the issuer, public client ID, API audience, and requested scopes; the
issuer's standard OIDC discovery document supplies protocol endpoints. The
client validates both documents over HTTPS and requires the discovered issuer
to match the Digital Fortress-provided issuer. It does not accept issuer or endpoint
URLs from an authorization callback. This metadata endpoint is unauthenticated
because it is needed before sign-in and contains no credentials. The client
rejects metadata bodies larger than 64 KiB while streaming the response, so a
chunked response cannot bypass the limit or force the client to buffer an
unbounded body.

After sign-in, the client validates the OIDC transaction and obtains an API
access token for the configured Digital Fortress audience. The account key is the
validated issuer plus the OIDC subject (`iss`, `sub`), never an email address
or display name. The API access token is sent only to the configured Digital Fortress
origin over validated HTTPS; it is not placed in WebView storage, the manifest
cache, logs, or diagnostics. Refresh credentials, if required by the provider,
use the platform-protected credential store described above.

On restart, before using a stored refresh token, the client compares the issuer
from the provider it just discovered with the issuer bound to the stored
account. If they differ, it must not send the refresh token to either issuer;
it requires a fresh sign-in and keeps the account's cached manifest visible.
If replacing a different account's credential entry fails, the client
invalidates the previous entry before accepting a memory-only session. This
invalidation decision tracks whether an entry may still exist separately from
whether the active session's latest tokens were saved, since a failed refresh
token rotation save can leave the prior credential entry intact. If
invalidation also fails, it rejects the account switch and retains the prior
active account so that it cannot be silently restored after restart.

**Restart and refresh-token rotation (owner-approved 2026-12-04; issue #176).**
The access JWT remains in memory and is never persisted. After restart, the
client restores the account's refresh credential from secure storage, verifies
the discovered issuer against the stored issuer, and requests a fresh access
JWT. If the provider rotates the refresh token, the client saves its
replacement to secure storage; a failed save is surfaced as a persistence
warning and the client must not claim the refreshed credential will survive
another restart. Expired or rejected refresh credentials require sign-in;
network failures remain distinguishable from confirmed credential rejection.

The cache contains only the authenticated, role-filtered client manifest DTO
returned by `GET /api/manifest`, together with its ETag, account key, and
refresh timestamp. It contains no token or unfiltered provider data. It is
stored in the OS-protected application-private data area and replaced
atomically. Each account has a separate cache entry. At startup, the last
account's cached manifest is rendered immediately with a visible stale or
refreshing state while the client attempts a network refresh. Per the owner's
selected offline policy, a stale entry remains visible until a successful
refresh replaces it or the user signs out. Signing out clears that account's
cache and credentials. Credential deletion must succeed before the client
discards the active account or reports sign-out complete; a failure remains
retryable and leaves the active session available. A different authenticated
account never sees the previous account's cache.

The client sends `If-None-Match` with that account's cached ETag. A `200`
response is parsed and validated against the manifest DTO before atomically
replacing the cache and timestamp. A `304` retains the matching cached DTO and
updates its successful refresh time; if no cache exists for the authenticated
account, the client retries once without a conditional header. Network,
provider, or token-refresh failures keep the account's previous manifest
visible and clearly marked stale; a `401` triggers at most one token refresh
and retry before reporting that sign-in is required. No partial response is
cached. A successful response for one account cannot update another account's
entry. The latest validated manifest and ETag also remain bound to the active
account in memory, even if an encrypted cache write fails, so later refreshes
can send the matching ETag and failure views can retain the latest data. This
in-memory entry is discarded on sign-out or account change.

#### Live catalog subscription (owner-approved design, 2026-11-30)

The owner selected live native updates and fail-closed behavior for server
Kubernetes synchronization failures. The approved Rust session host maintains
one authenticated `/api/manifest/changes` SSE subscription for the active
account. Bearer credentials remain in Rust and are sent in the Authorization
header, never in URLs or WebView storage. Stream parsing is incremental and
bounded; heartbeats do not cause manifest requests.

An initial/changed notification invokes the existing conditional manifest
refresh and publishes the resulting `SessionView` to the frontend. Reconnects
also revalidate the manifest, renew expiring tokens, and use bounded backoff.
Burst notifications are coalesced with a fixed maximum delay measured from the
first pending invalidation, and the long-lived stream does not hold the
session-state mutex. A stream `401` causes one token refresh and retry; if the
retry is also unauthorized, the host publishes a sign-in-required view and
stops that subscription. Sign-out, account/origin changes, and shutdown cancel
the subscription; an account/session generation rejects late events and
refresh results.

Every host-produced `SessionView` includes a monotonically increasing revision
for the lifetime of the host session manager. Command responses and pushed
events use this same sequence. The frontend ignores a view whose revision is
not newer than the latest applied view, preventing a delayed command response
from restoring data invalidated by a later push. The frontend retains valid
category/details navigation and existing manual Refresh behavior.

A confirmed server `unavailable` notification or manifest 503 hides the current
catalog, invalidates the account's in-memory and encrypted manifest cache, and
shows an explicit unavailable state. Credentials are retained for recovery,
and new embedded-site opens cannot resolve against invalidated cached data.
The stream continues reconnecting or listening for recovery; only a validated
manifest restores site data.

**Owner-approved policy change:** this is a narrow exception to the existing
owner-selected stale-cache policy above. Ordinary client network outages keep
the existing visibly offline cache behavior; a confirmed server synchronization
failure does not. Removing the encrypted manifest on confirmed unavailability
prevents restart from restoring a catalog already known to be invalid.
Previously opened external sites are not revoked by catalog notifications;
their own authentication remains independent. The owner approved these details,
and they are implemented.

Persistent cache data uses the platform-protected application-private storage
available to the client target; credentials remain in the separate OS
credential store and are never copied into the cache. If the required
protection cannot be established, the client reports the storage failure
instead of silently writing the manifest or credentials to an unprotected
location. Authelia public-client issuance, platform callbacks, token refresh,
and protected-storage behavior remain validation gates; this design is not
evidence that those integrations work.

#### Connectivity banner (owner-approved 2026-12-04; issue #153)

When the live subscription stops after sign-in expiry, or the client is
offline, reconnecting, or failed to refresh, the cached catalog stays visible
under CLIENT-018. Previously the only cue was a header Sign in button and a
status line on the Settings page, so stale availability (for example, a site
still marked Offline after its pods recovered) looked current.

The catalog and Settings pages show a persistent connectivity banner above the
content, separate from the transient message banner so sign-in progress and
errors do not overwrite it. It is a polite live region, cannot be dismissed,
and clears itself when a refresh succeeds:

- Sign-in required with a cached manifest: sign-in expired, sites may be out
  of date, with a Sign in again action using the existing sign-in flow.
- Offline or reconnecting: the Digital Fortress cannot be reached and sites
  shown are from the saved refresh time.
- Refresh failed: sites shown are from the saved refresh time, with a Retry
  action using manual refresh.

Server unavailability keeps its existing full unavailable state (CLIENT-082)
and does not show the banner. The owner chose to keep last-known site
availability badges unchanged; the banner is the stale-data indication. The
web experience's Blazor reconnect modal is out of scope.

#### Off-home-network connectivity context (issue #155)

When the connectivity banner is already visible and a completed home-network
check reports no matching local interface address, append a notice that the
device is away from its home network and internal sites may be unreachable.
Do not change the banner while that check is pending or cannot determine the
result; update it when a later check completes. A matching address leaves the
banner text unchanged. This is presentation context only: it does not change
site availability badges, reveal hidden internal sites, or grant access;
server-side role authorization remains authoritative.

#### Implementation choices (issue #12)

**[owner-selected 2026-11-28]** These choices make the draft above concrete.

**Metadata.** The Rust host fetches `/.well-known/digital-fortress-native-oidc` with
the onboarding HTTP policy: no credentials, no redirects, normal certificate
validation, and a ten-second timeout. It requires an `https` issuer, a
non-empty client ID and API audience, and an `openid` scope. Standard
discovery then comes from `{issuer}/.well-known/openid-configuration`, and its
issuer must equal the Digital Fortress-provided issuer exactly. Before refresh, the
discovered issuer must also equal the issuer stored with the account's refresh
token; a mismatch requires a fresh sign-in without transmitting that token.

**Redirects.** Linux and Windows use the fixed loopback redirect
`http://127.0.0.1:49152/oidc-callback`, matching the local Authelia registration.
The host binds that port on `127.0.0.1` only for one sign-in. It accepts a
single `GET /oidc-callback`, answers other paths with `404`, and reports an error
if the port is unavailable. Android uses the custom scheme redirect
`digital-fortress:/oidc-callback`, delivered by the Tauri deep-link plugin.
Any Android app can register that scheme. The owner accepted this risk:
PKCE, a single-use `state`, and the nonce prevent another app from redeeming
an intercepted code or injecting an unsolicited callback, but cannot prevent
a competing handler from blocking sign-in. A verified HTTPS app link was
rejected because its domain must be fixed at build time, while each
self-hosted Digital Fortress has its own domain. Sign-in times out after five minutes
and can be cancelled; a callback for a cancelled, expired, or already used
transaction is rejected. The selected Digital Fortress address cannot be changed in the
client while sign-in is pending, so a completed authorization result cannot
replace a different Digital Fortress's view. The five-minute expiry and cancellation
remain active through token exchange and the credential commit; a transaction
cancelled or expired during exchange cannot update the active account. Signing
out signals the in-flight sign-in cancellation as well as clearing the
transaction, so the browser-waiting command can finish promptly. The sign-in
operation ends at the successful credential commit. Its initial
manifest refresh is a separate operation, so a timeout or cancellation while
fetching sites cannot make the UI report failed sign-in after the account has
already been committed. The UI hides Cancel after that commit.

**Authorization.** The request uses `response_type=code`, PKCE S256, a fresh
`state`, a nonce, and the metadata scopes. It also sends
`audience={apiAudience}` because Authelia's explicit audience mode requires
the client to request it. The system browser opens the URL. The host
validates the ID token's signature against the issuer's JWKS, plus its
issuer, audience, expiry, and nonce. The account key is that token's `iss`
plus `sub`. The access token stays in memory.

**Credentials.** One credential entry per signed-in account is kept in the
platform credential store through `keyring-core` backends: Linux Secret
Service, Windows Credential Manager, and Android Keystore-protected storage.
The entry holds the Digital Fortress origin, issuer, subject, refresh token (when
issued), and a random 256-bit cache key. It never enters WebView storage,
logs, or diagnostics. If the store is unavailable, the client keeps that
session in memory only and warns that it must sign in again next time.

**Encrypted cache.** The cache for one `(origin, iss, sub)` account is
`manifest-cache/{sha256(origin, iss, sub)}.bin` in the application data
directory. It is XChaCha20-Poly1305 ciphertext under that account's cache
key, with the file name as associated data. The plaintext holds the origin,
issuer, subject, ETag, refresh timestamp, and validated manifest DTO. Writes
use a temporary file followed by a rename. At startup, the client displays
the cache only if decryption succeeds and every account field matches the
credential entry. Sign-out deletes the credential entry and cache file;
without the entry's key, a leftover file is unreadable. Including the origin
in the account scope stops a different Digital Fortress that uses the same identity
provider from displaying another Digital Fortress's sites.

**Site list.** After sign-in, or when a cache is displayed, the manifest view
replaces onboarding and uses the existing brand mark and system theme. Its
shared top header shows the manifest name instead of the default Digital
Fortress title, without repeating that name in the catalog below. It retains
the manifest description and the Settings gear, plus Sign in when sign-in is
required; refresh action and status, Sign out, and the Hide offline apps
switch are on the Settings page. The header content wraps on narrow
screens without horizontal overflow, with space below it before the scrolling
content. When no catalog is shown, the default Digital Fortress title remains
and catalog controls are hidden. The refresh status is one of: refreshing; up
to date with the refresh time; offline or failed, showing saved sites from
the refresh time; or sign-in required.

**[owner-approved 2026-11-28]** Catalog browsing starts with a responsive grid
of category buttons showing category names and site counts, not site cards.
Categories retain first-appearance ordering; uncategorized sites belong to
"Other". Selecting a category displays only its sites as a responsive card
grid, with a Back to categories action. A site with several categories belongs
to each category. Site details return to the selected category; another Back
returns to categories. Keyboard focus follows navigation and returns to the
activating card/category. Refresh retains a selected category or site only
while it still exists in the refreshed catalog; otherwise navigation returns
to the nearest valid parent. Signing out resets category selection.

The signed-in TypeScript keeps the app entry point as the composition root,
with profile/personal-site state, catalog navigation/history, and catalog DOM
rendering in cohesive modules. All native command calls pass through a typed
frontend host boundary; Rust remains authoritative for command validation and
effects. These boundaries do not change the command names or wire contract.
When a live catalog or profile update rebuilds the catalog, keyboard focus
remains on the same available action when possible; if that action is no longer
available, focus moves to a usable related catalog control.

**[owner-approved 2026-11-29]** Platform back navigation (the Android back
button or gesture) follows the same path as the in-app Back actions. Each
category, details, and Change address step records a same-document WebView
history entry, so the Android host's `canGoBack()`/`goBack()` handling pops
the client's own step before the activity exits. Back from site details
returns to the category list, then to categories, and leaves the app only from
categories. Back from Change address returns to the sign-in panel. In-app Back
actions consume the same entries, and when refresh, sign-out, or saving a new
address invalidates a step, the client discards its now-stale entries so a
later platform Back does not land on a missing view.

**[owner-approved 2026-12-04; issue #136]** Adaptive category browsing.
Settings offers a labeled, keyboard-operable Browse sites radio group after
Hide offline apps. Its choices are Automatic, Categories, and All sites. The
choice is stored in WebView-local storage. Automatic applies when no valid
preference is saved. Storage errors are reported visibly. Automatic counts
distinct visible sites after private-mode, internal-network, and Hide
offline apps filtering. It shows categories only when more than eight sites
remain; otherwise it shows all sites. Categories and All sites force their
layouts. The flat view shows each visible site once, ordered alphabetically by
name, as cards under a `Sites` heading. Each card uses the color of its first
category (or `Other`) as it would appear in the category view. Details opened from the flat view return to it. Platform
Back follows the same path; there is no category step. When visibility or the
preference changes the layout, an open site stays open if it remains visible.
Its Back destination becomes the new layout's list. Any category selection
and its history entry are discarded when the flat view is shown. When
switching to categories, an open site returns to the category chooser.
Settings and the choice remain available for an empty catalog.

Each site card shows the site's icon, name, description, and
`Private` and `Internal` badges. Badges do not grant access. Private mode
(below) decides whether private sites are shown, and home-network
presentation decides whether internal sites are shown. The icon is a Bootstrap Icons class from the bundled
font. A class that is not `bi-` followed by lowercase letters, digits, and
hyphens falls back to `bi-globe`.

### Home-network presentation (owner-approved; issue #53)

The native client accepts the optional `homeNetworkCidrs` array in a version
1 manifest, validates every IPv4 or IPv6 CIDR, and retains it in the
encrypted manifest cache. A missing field or an empty array uses the default
`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, and `fc00::/7` ranges.
A nonempty list replaces these defaults. Invalid fields or entries invalidate
the complete refresh instead of replacing a previously valid cached
manifest. Older manifests and caches without the field remain usable.

The Rust host compares the selected ranges against every assigned local
interface address, including VPN and virtual interfaces, without sending
network requests. Default ranges exclude loopback and link-local addresses;
an operator may explicitly configure ranges that include them. CIDR address
host bits are ignored for matching. A match is only a presentation hint: it
does not establish that the device is at home or authorize any content.

While no address matches, internal sites are hidden from category counts,
cards, and details; other sites and private-site behavior are unchanged. The
client reevaluates when a manifest is displayed or refreshed, when the app
returns to the foreground, and at least every ten seconds while the manifest
is displayed. Until the first check succeeds, or if interface inspection
fails, internal sites remain hidden; failures are reported in the client.
If a selected category or site becomes unavailable, navigation returns to the
nearest still-visible parent. The existing server role checks remain
authoritative.

### Private mode (proposed; owner decisions 2026-12-06)

Private mode is a hidden, temporary catalog state for sites the manifest
marks `IsPrivate`. It applies only to the native client; the web keeps using
browser private-mode detection. Like home-network presentation, it is a
presentation boundary and does not grant access: the server still filters the
manifest by roles only (AUTH-011).

**Visibility.** Outside private mode, private manifest sites are hidden from
category counts and membership, cards, the all-sites layout and its Automatic
count, and details, the same way that internal sites are hidden away from
home. In private mode, every otherwise visible site is shown, including
private sites with their `Private` badge. Internal-network and Hide offline apps
filtering still apply. Personal sites have no private flag and are
unaffected.

**Entering and exiting.** There is no visible menu item or Settings control.
While a signed-in catalog or Settings is displayed, five activations
(taps, clicks, or keyboard or assistive-technology activations) of the header
brand mark within three seconds toggle private mode. The brand mark is a
focusable button labeled with the app name, so TalkBack and keyboard users can
reach the Android entry point without a visible private-mode control. On Windows and Linux, `Ctrl+Shift+P` also toggles it. Each toggle is
announced through a polite live region (`Private mode on` / `Private mode
off`). The gesture is ignored while the sign-in panel, onboarding, or the
embedded website viewer or a tab overview is displayed; it remains available
on the catalog while its tab-switcher button is shown.

**Indicator and exit (owner-selected; issue #224).** While private mode is
active, the header shows a `Private` button on its bottom divider, rather
than beside the Digital Fortress name. The divider extends along the same
line as the button and uses the distinct, theme-matched private-mode color
that meets the existing contrast requirements. The button is keyboard and
assistive-technology accessible, with the accessible name `Exit private mode`.
Activating it performs the same exit as the hidden gesture: close all website
tabs, reset navigation, and retain embedded cookies. The button is hidden
outside private mode; entering private mode still requires the hidden gesture.

**Host state.** The Rust host owns the private-mode flag in memory and
reports it with the session view, so a frontend reload cannot silently
restore or drop it. Launch commands (`launch_site_app`,
`open_site_in_browser`, and `open_site_in_app`) refuse a private manifest site
outside private mode, in addition to the existing role, availability, and
platform checks. Website tabs are source-qualified (`managed:<id>`), so a tab
is private when its managed manifest site is private in the current manifest;
the host refreshes each open tab's privacy from the manifest before filtering,
selecting, or saving tabs, so a live update that makes an open site private
takes effect immediately. Outside private mode the host refuses to select or
restore such a tab in its shared selection path (including reopening it from
the catalog, the fallback after closing the selected tab, and Android native
tab controls) and omits it from the open-tab snapshot and tab overview. In
either mode, tab persistence writes the restoration list without private-site
tabs, including not-yet-restored entries the current manifest marks private; a private selected tab is saved as the nearest remaining non-private tab,
or no selection when none remains.

**Exiting resets the app, not the embedded session.** The host performs the
exit as one command: it leaves private mode, returns a new session-view
revision so an older catalog snapshot cannot restore private mode in the
frontend (the frontend still applies that snapshot's catalog), hides the embedded viewer, and performs the website-tabs Close all
action, which closes every open tab, releases its webview and Back history,
and persists an empty restart-restoration list. Because private mode ends
before tabs close, a private-site tab that fails to close is already hidden
and unselectable, and the viewer is hidden again after the failure. The host
keeps the failure as the tab warning and reports that closing is pending and
whether hidden tabs remain, so the tab switcher stays available with Close all
and a retry that repeats Close all, even when no tab is visible; the exit is not undone. It then
closes the app chooser and Settings, drops category and site selections,
discards the Digital Fortress navigation history entries, and shows the
catalog's top level. Exiting does not clear embedded cookies or browsing
data. The shared embedded profile, including the internal identity provider's
SSO session, stays signed in under CLIENT-105. Tabs for private sites are never
written to the restart-restoration list. Digital Fortress sign-in, the manifest
cache, profile, and device preferences are kept.

**Automatic exit.** Private mode also exits with the same reset after five
minutes without pointer (including movement), touch, wheel, scrolling, or
keyboard input in the Digital Fortress UI.
The timer pauses while the embedded viewer is in the foreground of the
focused app window, because
input inside remote content cannot be observed, and restarts when the viewer
returns to the catalog. The client uses the host's viewer-visibility state
(the desktop frame webview or the Android native viewer overlay) rather than
document visibility, because the catalog document stays visible beneath the
viewer in the same window or activity. The catalog's own tab overview is
Digital Fortress UI, so its input resets the timer. Time spent in the background, with the window
hidden, or with the window unfocused counts as idle, including while a tab is selected, and is checked when
the app resumes. Sign-out ends private mode. Private mode is never persisted,
so closing or restarting the app always starts in normal mode.

**Android system task previews (owner-approved).** Private mode protects the
entire original application Activity, including the catalog, Settings, tab
overview, and embedded viewer, from appearing in the system Recent apps
preview. The task remains in Recent apps with a platform-provided neutral
representation; its exact appearance is platform-dependent. This is separate
from the in-app tab overview and does not change catalog authorization.

On Android 13 and newer (API 33+), the Activity uses
`setRecentsScreenshotEnabled(false)` without adding `FLAG_SECURE`; ordinary
screenshots and screen recording remain subject to existing platform policy.
On Android 7 through 12 (API 24–32), the Activity uses `FLAG_SECURE`. The owner
accepts that this fallback also restricts screenshots, screen recording, and
capture on insecure displays while protection is active. External applications
and the system browser are outside this Activity's protection.

The Rust host remains authoritative for private mode and establishes native
protection through the Android plugin before publishing private mode or
allowing private content to appear. The plugin applies the policy on the
Android UI thread and reapplies it before private content can appear after
Activity recreation within the same host process. Protection survives
catalog/viewer switches and background/foreground transitions; it does not
depend on an embedded WebView being selected or visible. Neither the
private-mode flag nor the protection state is persisted to disk.

Exit, timeout, and sign-out retain protection through native viewer cleanup
and the frontend's normal-mode reset. A host flag change or an IPC return is
not proof that private pixels have disappeared: protection is released only
after the viewer is hidden and the current normal-mode catalog frame is ready.
Completion is tied to the host revision and an appropriate native drawing
boundary, not an arbitrary delay, so an older exit cannot unprotect a newer
private session. Entry failures do not expose private mode. Incomplete cleanup
or failed release retains protection and reports a retryable error through
the existing client error presentation. Releasing this feature's fallback
must not remove a `FLAG_SECURE` restriction owned by another feature.

Process restart retains the existing normal-mode startup behavior. Preview
protection does not clear embedded cookies or browsing data, change desktop
capture behavior, or retroactively remove images captured before protection
was active.

### Direct catalog launch (owner-selected direction; issue #137)

The primary action on an available site card opens its matching registered
app. If exactly one app matches the current platform, select it; if several
match, offer a keyboard-accessible chooser. Platform matching remains the
same as the apps section in site details. A separate labeled, keyboard-accessible
details action opens the existing details and usage guide, including for
offline sites. Offline cards do not launch sites or app protocols.

The host resolves the site and selected app against the current authorized
manifest, checks availability and the current platform, and validates
destinations before opening them. The current manifest serves as the app
destination allowlist; there is no separate per-scheme registry. The UI
selection identifies a catalog entry, not a launch or store URL the host can
open directly. If a refresh replaces the selected app's URI, an older
selection is rejected before either the app or its store page opens. The
generic external-link command accepts only HTTP(S) links. Service-specific
handoffs build on this boundary without repeating server-side role checks.
The system opener delegates URI-handler resolution and
launch to the platform: Windows and Linux use their registered URI handlers;
Android resolves the URI through its intent system. Handler resolution is
best-effort and does not prove that a particular app started. If the opener
cannot open the app URI, the host opens the app's validated HTTPS installation
destination. Missing or invalid app and installation destinations, or failure
to open the installation destination, are reported visibly and accessibly
without silently opening a different app or website.

When no app matches the platform, an HTTPS website opens through the existing
authorized, isolated embedded-site path. An HTTP website opens in the system
browser, never in the embedded view. Missing or invalid website destinations
are reported. On opening the chooser, focus moves to the first enabled app
choice, or to Cancel if none is enabled. On dismissal, focus returns to the
launch action if it remains enabled; otherwise it moves to an enabled catalog
control, such as Back. The chooser and details action provide a way back to
the originating category. Embedded browsing returns to the view that initiated
it and retains the existing origin, cookie, and token isolation rules.

**Details.** The separate details action opens a view, with Back in the header row. It
shows the icon, name, badges, and description. When the site has an
`http(s)` URL, an Open site action opens it in the system browser. Usage
instructions are rendered from Markdown with `marked` and sanitized with
DOMPurify. Activating a rendered `http(s)` link opens it in the system
browser; other link schemes are inert. The existing `default-src 'self'` CSP
still blocks remote images. The apps section lists only apps for the current
platform: `linux` on Linux, `windows` or `microsoft` on Windows, and `google`
on Android. Each app has an Open action for its launch URI, rejecting
`javascript`, `data`, `file`, and `vbscript` as the server does. When its
store ID is an `https` URL, the app also has a Get app action. All opening
goes through the Rust host's opener, never WebView navigation.

**Embedded site browsing (owner-approved 2026-11-29; implementation added, platform verification pending).**
Keep the native client's public OIDC sign-in in the system browser. On an
explicit Open in app action, the Rust host opens the authorized site's
`https` URL in a separate remote webview, never in the Digital Fortress UI
webview. The remote webview receives no Tauri IPC capabilities and no Digital Fortress
access or refresh tokens. It uses its own embedded browser session: when a
site redirects to the configured identity provider, the user may sign in
there once; sites protected by that same provider can then use that
webview-managed session. The system-browser cookie is never read, copied, or
injected, so the first embedded visit can require an additional sign-in.
On Linux and Windows desktop, store this session in a dedicated webview data
directory rather than the Digital Fortress UI's profile. Android uses its app-wide
WebView cookie manager, which is separate from the system browser, and flushes
that platform store when the embedded activity pauses. The client does not
modify cookie contents or expiry.

**Native session continuity (owner-approved 2026-12-04; issue #176).**
Preserve cookies only in the isolated embedded webview profile and let the
site or identity provider control their expiry. A provider-issued persistent
cookie, including one obtained through its own Remember me option, may survive
closing and reopening the app when the platform webview supports it. A
session-only cookie may require the user to authenticate again after the
webview session ends. The native app does not copy system-browser cookies,
read or serialize embedded cookies, or change cookie expiration. Digital
Fortress sign-out continues to clear the embedded profile.

The host derives the identity-provider origin from the validated signed-in
account. Top-level navigation is allowed only to the current site's HTTPS
origin or that identity-provider origin (HTTPS, except loopback HTTP allowed
by the existing development policy). Other origins and new-window
requests go through the system opener. Keep the existing system-browser Open
site action as the fallback. Reuse the embedded webview session across
authorized sites; on Digital Fortress sign-out, close it and clear its cookies before
completing sign-out. Close the active remote view before clearing its data;
desktop uses a hidden blank webview against the dedicated profile for cleanup.
Tauri's Android clear-browsing-data operation does not clear cookies, so
Android uses a native WebView cookie-clear operation; this platform behavior
remains unverified until tested on a device or emulator.
The cookie-clear Android library uses a Gradle namespace distinct from the
app namespace; Tauri registers the plugin using its Kotlin package.
This does not promise that arbitrary sites accept Authelia authentication:
SSO works only when the site is configured to trust the same provider.

### Embedded navigation frame

**[owner-approved behavior 2026-12-04]** Embedded browsing has a persistent,
app-owned frame showing the manifest site's name, navigation actions, and the
current page's title. The frame is outside
the remote document, so site navigation cannot remove it or impersonate its
controls. Its controls remain visible without overlapping site content and
respect mobile safe areas and the client's system light/dark theme.

**[owner-approved 2026-12-04; issues #147, #164]** The frame header is a
single compact row: an icon-only ← Back button (accessible name “Back”, 44px
touch target, no fill or border at rest), the manifest site name, a subtle “·”
divider, and the current page's title. The title comes from the remote
main-frame document and is shown only while that document is on the site's
origin; on the identity-provider origin the header shows the generic
“Sign in” instead. When there is no usable title, the header shows only the
site name, without the divider. A previous page's title does not outlive the
next main-frame load. The remote site controls its title, so the frame treats
it as untrusted display text: plain text only, whitespace collapsed, and at
most 80 characters. The manifest site name always comes first and stays
visible; when width is constrained the page title truncates first. Errors
appear below that row.

**[owner-approved 2026-12-04; issue #147]** Loading is indicated in trusted
app chrome. When an embedded site opens, a centered indeterminate spinner
fills the content area below the header and the remote view stays hidden
until its first main-frame load ends, whether it succeeds or fails. During
later main-frame loads, a thin indeterminate linear progress bar runs along
the bottom edge of the header without covering site content. Indicators hide
when the load ends; there is no timeout. Both are announced accessibly as
busy/progress and follow the client theme.

Back traverses the embedded site's actual webview history. When no previous
page remains, Back closes the remote view and restores the Digital Fortress
view that launched it. Android's back button and gesture use the same
behavior rather than exiting the activity or navigating the hidden Digital
Fortress webview. Returning retains the embedded cookie session for later
visits; Digital Fortress sign-out still clears it under CLIENT-053.

**[owner-requested; issue #202; updated by tabs in #212]** The trusted frame
also provides icon-only Home and Close actions, aligned to the right of the
header. Close closes the selected tab regardless of remote history; the client
selects a neighboring tab or returns to the catalog when none remain.

**[owner-approved; issues #202, #205]** Home clears the embedded webview's navigation
history and loads the original site URL resolved from the active manifest. A
site redirect may determine the final displayed page, but Home leaves no
earlier embedded page reachable with Back and does not clear the embedded
cookie session. While Home is loading, Back returns to the launching Digital
Fortress screen instead of traversing the discarded history. Android tracks
the actual main-frame load URL, including platform normalization and
redirects, so completion releases the history reset and subsequent browsing
uses normal Back behavior.

**[owner-approved; issue #204]** The frame provides an icon-only Refresh
action immediately beside Home on Android, Windows, and Linux. Refresh reloads
the current page in the selected tab's existing remote webview, retaining its
history and cookies rather than performing Home navigation. It uses the
existing main-frame loading indicators and reports control failures for an
explicit retry. The button has the accessible name “Refresh” and a 44px minimum
touch target.

Android additionally supports native pull-to-refresh in the embedded content
area. Only a downward pull past the native refresh threshold at the top of the
WebView, while no main-frame load is active, triggers the same reload action.
Horizontal, cancelled, below-top, and loading-time gestures do not refresh.
Load completion dismisses the pull indicator. The wrapper belongs to trusted
native chrome; no script, IPC capability, or token is injected into remote
content, and the existing origin policy remains unchanged.

The page title is shown only for the authorized site's origin. A redirect to
the configured identity provider is represented by the generic label
“Sign in”; the provider's host, path, and title are not shown. Other origins
show no page title. The title is non-interactive plain text: each run of
whitespace or control characters becomes one space, and a title longer than
80 characters is shortened to 79 characters plus an ellipsis. An empty title,
or a platform placeholder that repeats the page URL, counts as no title.
Script-driven title changes on the same document update the header; when a
main-frame load ends without the new document supplying a title, the previous
title is cleared.

Navigation controls are implemented in trusted app/native chrome, not
injected into a remote page. Remote content retains no Tauri IPC capability,
and host-side authorized-site resolution and exact-origin navigation limits
remain unchanged. An error opening or controlling the embedded view is
reported rather than leaving an apparently successful but unusable frame.

**[owner-approved scope 2026-11-29]** Apply the frame to Android, Windows,
and Linux. Each platform retains its separate remote webview and supplies
trusted app-owned chrome; Android additionally intercepts platform Back
while the embedded view is active.

**[owner-approved hosting; issue #213]** Desktop retains isolated child
WebViews in its original window. Android hosts plain remote WebViews in a
native overlay within the original catalog activity, not a second Tauri
window or native activity. The catalog's launching content remains intact
underneath. The Rust host still
resolves the authorized site and supplies its URL, name, and validated issuer
origin to the native plugin. The native WebView enforces the same exact-origin
policy and opens other origins and new windows externally; it has no Tauri
bridge or Digital Fortress tokens. Back at the first page hides the viewer
and reveals the catalog. Closing before sign-out also uses the native
plugin, before the existing cookie-clear operation. Opening failures are
returned to the host; navigation failures remain visible in native chrome.
Repeated opening and returning must preserve the Digital Fortress view and embedded
cookies. Linux and Windows retain their existing child-webview frame.

### Tab overview and same-window navigation (owner-approved; issue #213)

Replace the horizontal tab strips in the catalog and trusted viewer with a
compact, accessible grid-icon button on Android, Windows, and Linux. Activating
the button displays an app-owned overview in the current window with each
site's name, selected-state indication, an individually named close control,
and Close all. The overview uses names rather than remote page screenshots.
It also retains visible storage/restoration warnings and explicit retry
actions.

The grid icon is the sole tab-switcher control; its accessible name retains
the number of open tabs without displaying a number. The viewer's Catalog
action appears inside the overview instead of as a separate grid icon in
the header. In the catalog, the grid icon sits in the header beside the
Settings control rather than on its own line. The same header row carries a
single left-aligned Back action whenever Settings, site details, or a
category's list is shown, replacing the Back buttons that previously sat at
the top of that content.

On Android, the viewer's grid icon reuses the catalog's web overview instead
of a separate native overview: activating it hides the viewer, reveals the
catalog, and opens the catalog overview with an added Catalog action.
Dismissing that overview reselects the previously displayed tab, so the user
returns to the website that opened it; Catalog leaves the catalog shown.

Selecting a tab dismisses the overview and resumes its existing page, history,
title, and loading state without reloading. Back dismisses the overview before
following website history or leaving the viewer, restoring the catalog or
website that opened it. Closing an item from the overview keeps the overview
open while other tabs remain; closing the final tab or Close all returns to
the catalog. Closing the currently displayed tab outside the overview retains
the existing next/previous selection behavior. Keyboard focus returns to the
overview trigger on dismissal and moves to a neighboring item after closure.

Android hosts its plain, isolated website WebViews and trusted frame in an
app-owned native view above the catalog within the existing activity. Opening
and selecting sites never start another activity. Returning hides the viewer
and reveals the original catalog content without replacing it. The viewer
observes the catalog activity lifecycle to pause/resume and release WebViews;
activity recreation retains trusted identities and reconstructs lost WebViews
only from validated entry URLs on the next explicit open or selection. This
avoids Tauri's singleTask catalog launch mode clearing a viewer activity above
it in the task.

On Windows and Linux, the catalog, trusted viewer chrome, and remote child
WebViews share the original native application window. Changing between
catalog, overview, and website changes which local/remote views are visible,
not which native window is foregrounded. Remote website content remains in
separate capability-free WebViews, never in the trusted catalog or frame
document. Trusted-caller checks and view sizing follow that shared-window
ownership.

This changes tab presentation and native window/task ownership only. Existing
source-qualified identities, authorization reconciliation, encrypted restart
restoration, cookies, sign-out cleanup, exact-origin restrictions, and
system-browser handling of external navigation and website popup requests
remain unchanged.

### Open website tabs (owner-approved; issue #209)

Android, Windows, and Linux use one trusted embedded viewer and the tab
overview described above. The catalog also exposes that overview, so users can
resume a website without launching it again. Tabs use source-qualified site
identities; managed and personal entries remain distinct even when their URLs
match. Launching an already-open identity selects its existing tab without
reloading it. Other launches retain the current app-protocol and external
browser behavior and do not create tracked tabs.

Each live tab owns its webview, page, Back history, loading state, and title.
Only the selected tab is visible. Switching tabs retains those states.
The viewer's Catalog action returns to the launching catalog screen without
closing any tab. Back traverses the selected tab's history; at its beginning
it returns to the catalog and retains that tab. This supersedes the close-on-
empty-history behavior in CLIENT-064 and CLIENT-070. Home continues to reset
only the selected tab's history and reload its entry URL.

Each tab has an accessible individual close action. The frame's existing Close
action closes the selected tab. If tabs remain, the viewer selects the next
tab in display order, or the previous tab when closing the last tab in order.
Closing the final tab returns to the catalog. A labeled Close all action is
available in both viewer and catalog; it closes all tabs immediately, without
confirmation, and returns to the catalog. Closing or returning does not clear
cookies; sign-out continues to close all tabs and clear the shared isolated
embedded browser profile before reporting success.

Restart restoration stores only the ordered source-qualified site identities
and selected identity, encrypted and scoped to the configured Digital Fortress
origin, server instance, validated issuer, and subject. It does not persist
visited URLs, remote page titles, cookies, tokens, or Back history. After a
restart and successful current catalog/profile validation, matching authorized
HTTPS sites reopen at their current entry URLs. Removed, offline, HTTP, or
otherwise unlaunchable sites are omitted. Account or instance changes and
explicit sign-out close all live tabs and clear the previous restoration list.
Without secure storage, tabs remain available in memory and the client reports
that restart restoration is unavailable. Storage, restoration, creation, and
control failures are surfaced for retry, never represented as completed work.

Remote tabs retain the existing exact site/issuer-origin navigation policy and
have no Tauri IPC or Digital Fortress tokens. Only trusted local chrome and
the catalog can enumerate, select, or close tabs. Desktop child webviews remain
under trusted app-owned chrome in the original window; Android retains the
catalog in the same activity and uses its native trusted viewer to manage
separate remote WebViews. Closing
a tab releases its webview and callbacks; returning to the catalog retains them.
Android activity recreation retains trusted tab metadata and recreates lost
WebViews from validated entry URLs, never from Bundle navigation data. Native
user mutations notify the Rust host independently of catalog visibility.
The host serializes reconciliation with tab commands, reads the latest native
snapshot, and reports persistence warnings in the foreground native frame.
Live catalog/profile updates reconcile scope independently of UI polling.
Restoration carries its original scope through destination resolution and
awaited operations; retries require current catalog/profile validation.
Obsolete results are discarded rather than retained for another account.
Unreadable restoration storage does not prevent live-tab enumeration. Its
warning exposes retry and explicit Close all recovery of the saved list.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Native framework | Tauri v2 with a Vite frontend and minimal Rust bootstrap. **[inferred]** | Browser-only application or another native shell. | These are the checked-in crate and configuration. |
| Current client scope | Placeholder shell only. **[inferred from developer guide]** | Digital Fortress-connected client. | The developer guide documents the current non-integration. |
| Native authentication | Separate public OIDC client with system-browser code flow and PKCE S256. **[owner-selected 2026-11-27; not validated]** | Digital Fortress-mediated session/API flow. | Avoids embedding the confidential web secret or assuming shared browser cookies; requires provider and API compatibility. |
| Native OIDC configuration | Fetch non-secret issuer, public client ID, API audience, and scopes from the Digital Fortress's unauthenticated `/.well-known/digital-fortress-native-oidc` endpoint. **[owner-selected source; endpoint contract proposed]** | Manual issuer/client ID fields; build-time configuration. | Supports different Digital Fortress deployments while keeping the Digital Fortress URL as the user's sole endpoint selection. |
| Manifest cache | Cache only the API's filtered DTO per validated `(iss, sub)`; show it as stale until successful refresh or sign-out. **[issue #12; owner-selected offline policy 2026-11-27]** | No offline cache; time-limited stale display; account-independent cache. | Preserves useful startup while preventing one authenticated account from displaying another account's manifest. |
| Sign-in redirect | Fixed `http://127.0.0.1:49152/oidc-callback` on desktop; `digital-fortress:/oidc-callback` custom scheme on Android. **[owner-selected 2026-11-28; desktop path updated 2026-11-28]** | Ephemeral loopback port; verified HTTPS app link; loopback on Android. | Matches the Authelia registration; app links need a build-time domain that self-hosted Digital Fortresses cannot share. |
| Cache protection | XChaCha20-Poly1305 file encrypted with a per-account key held in the platform credential store. **[owner-selected 2026-11-28]** | Owner-only file permissions. | Uses the credential store's protection on every target and makes sign-out cryptographically discard the cache. |
| Site list presentation | Category-grouped card grid with Private/Internal badges and a details view rendering sanitized Markdown and current-platform apps. **[owner-selected 2026-11-28]** | Flat grid with filters; compact list; direct launch; hiding private sites. | Mirrors the web digital fortress's catalog while keeping launch decisions explicit. |
| Category browsing | Browse sites on Settings offers Automatic, Categories, and All sites. Automatic uses categories only for more than eight visible sites. The choice is remembered per device. **[owner-selected 2026-12-04]** | Always category-first; a header control. | Small catalogs open sites directly. Settings keeps the header compact. |
| Embedded site session | Separate remote webview; its own Authelia login and cookie session; only the current site and configured issuer origins may navigate; no Digital Fortress tokens or Tauri IPC. **[owner-approved 2026-11-29]** | Copying the system-browser cookie; injecting the Digital Fortress API token; opening all sites without navigation controls. | Browser cookie stores are not shared; the API token is audience-bound to Digital Fortress; per-site origin limits and no IPC keep remote content outside the native command boundary. |
| Private mode | **[owner-selected 2026-12-06]** Hidden five-tap brand gesture (plus `Ctrl+Shift+P` on desktop) toggles an in-memory, host-owned mode that shows private sites; exit, five idle catalog minutes, or restart closes all website tabs and returns to the catalog; the embedded cookie/SSO session is kept. | A labeled Settings toggle; showing private sites with a badge; clearing the shared embedded profile on exit; a separate throwaway embedded profile; exiting on background. | Keeps private sites out of casual view without new storage, and keeps the internal SSO session signed in. |
| Home-network presentation | **[owner-approved; issue #53]** Hide internal sites unless an assigned local interface matches the configured or default CIDRs. | Disable internal sites; check only the Digital Fortress route. | Uses the digital fortress's visibility hint without treating a private address as proof of trust. |
| Manual Digital Fortress URL check | Rust host optionally resolves an externally supplied well-known document, then probes `/api/manifest` without credentials or redirects; the confirmed origin is saved untrusted. **[issues #15 and #16]** | Probe from the WebView; follow redirects; save on entry. | Keeps the network policy out of the WebView CSP, avoids leaking requests to redirect targets, and preserves confirmation and no-trust criteria. |
| Visual identity | System light/dark Fluent-style neutrals and blue controls, the concentric-walls mark shared with the app icon and web service, and category colors assigned by display order. **[owner-selected 2026-11-30]** | Match the portal's dark scheme only; replace category colors with neutral cards. | Aligns the app with the web Digital Fortress while retaining the owner's preferred system themes and category distinctions. |
| Website version source | `Digital-Fortress-Version` header on the existing manifest probe; startup re-probes the saved origin. **[owner-selected 2026-11-28]** | Anonymous `/api/version` endpoint; field in the well-known document. | No extra request during a check; works without a well-known document. |
| UI verification | Shared Node E2E assertions use platform adapters. **[inferred]** | Separate assertions for each platform. | `DigitalFortress.Client/tests/client.test.ts` shares assertions and adapters. |
| Desktop package formats | **Owner-selected for #192:** unsigned Tauri MSI for Windows x86_64 and ARM64; AppImage for Linux x86_64 and ARM64; Flatpak deferred. WebView2 uses `downloadBootstrapper`. | NSIS/MSIX, signed MSI, or Flatpak as the initial Linux package. | Uses the requested installer and current Linux artifact, and defers extra distribution infrastructure and signing. |
| Native update delivery | **Owner-selected for #27/#28:** no desktop auto-updater yet; Android checks GitHub Releases on launch and prompts for a newer release on the selected channel. Stable is the default; prereleases are opt-in. Install remains user-initiated; no F-Droid repository or silent Android install. | Signed Tauri updater feed; F-Droid-compatible repository; managed silent install. | Reuses GitHub Releases and avoids a new update service. |
| Desktop deep-link registration | **Owner-selected for #192:** register the `digital-fortress://` scheme on Windows and Linux; opening it only launches the app, without processing the URL. | Leave desktop registration unconfigured or route the URL payload. | Satisfies the requested desktop URL-scheme registration without adding URL-driven behavior. |

## Open Questions & Future Decisions

### Planned

1. None. Private mode decides how `IsPrivate` sites are presented. The
   home-network behavior for `IsInternal` is described above for issue #53.

### Deferred

1. What user need should the native client solve beyond displaying a shell?
2. Resolved 2026-11-27: the owner selected the public-client model. Its
   Authelia and platform prerequisites remain unvalidated.
3. Should iOS become an additional release target?
4. Desktop installers, signing, production packaging, and Digital Fortress integration
   are not part of the current release scope.

## References

- HLD: `docs/high-level-design.md` — Approach and System Design
- EARS: `docs/intent/native-client/native-client-specs.md`
- Product scope and platform checks: `developer.md` — Native client
- Server identity boundary: `docs/intent/identity-and-access/identity-and-access-design.md`
- UI and Vite: `DigitalFortress.Client/index.html`, `DigitalFortress.Client/vite.config.ts`,
  `DigitalFortress.Client/package.json`
- Tauri host: `DigitalFortress.Client/src-tauri/`
- Tests and adapters: `DigitalFortress.Client/tests/`
- Smoke/setup scripts: `DigitalFortress.Client/smoke-linux.sh`,
  `DigitalFortress.Client/smoke-windows.ps1`,
  `DigitalFortress.Client/scripts/android-smoke.sh`,
  `DigitalFortress.Client/setup-webdriver-windows.ps1`
- CI: `.github/workflows/build.yaml`, `.github/workflows/android.yaml`
  and `.github/workflows/native-release.yaml`
- Release signing configuration: `.github/scripts/configure-android-signing.mjs`
- Release tests: `.github/scripts/native-release.test.mjs`,
  `.github/scripts/android-signing.test.mjs`
