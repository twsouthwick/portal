# Arrow: Native Client

Tauri desktop/mobile shell and its platform-adapted smoke and UI verification.

## Status

**MAPPED** — first reconstructed 2026-11-27. The native client checks and
saves an untrusted origin, then signs in through the system browser (issue
#12), caches the manifest encrypted, and shows a category chooser with a drill-down site grid
with a details view and an isolated embedded-site webview. Real-provider,
credential-store, embedded browsing, Android platform-back, and deep-link
validation remain pending. Its onboarding screen uses the Digital Fortress name.
Approved MinVer versioning and signed multi-ABI Android packaging are
implemented; hosted-run verification remains pending. Optional well-known
discovery (issue #16) is implemented in the Rust host; native UI end-to-end
coverage remains pending. The owner selected the public-client authentication design on
2026-11-27; real-provider and platform validation remain.
Owner-approved home-network presentation (CLIENT-059–062) is implemented
with Rust and DOM regression tests, a Linux Tauri IPC check, and Windows and
Android cross-compiles of the network module performed before the rebase.
Authenticated native presentation and Windows and Android network detection
remain unverified.
Owner-approved startup bootstrap (CLIENT-067–069) hides onboarding and digital fortress
controls until the saved origin and local session resolve, then displays a
cached catalog without waiting for the network. DOM regressions and a frontend
production build cover the shared UI; Android-device startup remains unverified.
The owner approved an embedded navigation frame for Android, Windows, and
Linux (CLIENT-063–066). Its design and requirements are approved, and the
trusted frame and history-aware Back behavior are implemented. Frontend and
Rust regressions and Linux, Windows, and Android Rust compilation passed before
the theme update, as did Android APK compilation and Robolectric Back, Return
to Digital Fortress, cookie retention, narrow layout, and safe-area tests.
The owner selected system light/dark Fluent-style neutral surfaces and blue
controls while keeping colored category tiles and the shared concentric-walls
mark. Shared webview contrast regressions and the Android frame's four
Robolectric API 35 tests passed in an isolated library build after merging
main, along with six embedded-activity tests. The full Tauri Android APK has
not been rebuilt for this update; native-device validation remains pending.
Owner-approved offline availability (CLIENT-075–077) is implemented with Rust
DTO/cache and embedded-opening regressions, shared DOM tests, a frontend
production build, and mocked-host browser previews. After merging the theme,
the filter boundary has contrast regression coverage in both themes and the
dark preview was checked at 520 CSS pixels. Native-device validation remains
pending.

The owner approved live catalog subscriptions on 2026-11-30, preserving ordinary
offline cache behavior but invalidating cache on confirmed server unavailability.
CLIENT-078–084 and revised CLIENT-018 are implemented with session-crate and DOM tests;
the Tauri wiring compiles but native-device streaming is unverified.

The owner-approved Android return repair (CLIENT-070) replaces the second
Tauri window with a dedicated, non-exported `EmbeddedSiteActivity` and a plain
WebView. The original Digital Fortress activity and launching details remain
underneath; Back at the first page, Return to Digital Fortress, and host close
release only the embedded activity without clearing cookies. Exact site/issuer
origins and external-link handling remain enforced without a remote IPC bridge.
Eight Android Robolectric tests, a release library build, the Android Rust host
check, five desktop frame/policy tests, and 33 frontend regressions pass after rebasing onto the Digital Fortress
rename. Full-APK and native-device reproduction and verification remain pending.

Owner-approved one-action onboarding (2026-11-30, CLIENT-071–073) replaces
the introduction and separate check/save/sign-in controls with a compact,
centered Connect form. Connect checks asynchronously, displays and saves the
resolved origin (including discovery aliases), and automatically starts the
existing browser sign-in. DOM regressions cover sequencing, stale checks,
duplicate submissions, save errors, cancellation, retry, and catalog display.
The frontend production build passes; browser geometry at 320 and 800 CSS
pixels shows no horizontal overflow and keeps the version footer visible.
Real-provider and native-device validation remain pending.
The desktop WebDriver adapter now checks visible buttons as well as paragraphs
for text queries; a regression covers the Connect assertion that failed on
both Windows CI architectures. A new hosted CI run remains pending.
Platform Back during an address check invalidates the attempt; during saving
and handoff it preserves the address flow. Cross-module regressions cover late
results, repeated Back, and save failure; Android-device validation remains
pending.

## References

### HLD
- `docs/high-level-design.md` — Approach and System Design

### LLD
- `docs/intent/native-client/native-client-design.md`

### EARS
- `docs/intent/native-client/native-client-specs.md` — 84 specs

### Tests
- `DigitalFortress.Client/tests/client.test.js`
- `DigitalFortress.Client/tests/desktop-tauri.test.js`
- `DigitalFortress.Client/tests/footer-layout.js`
- `DigitalFortress.Client/tests/onboarding.test.js`
- `DigitalFortress.Client/tests/sites.test.js`
- `DigitalFortress.Client/tests/embedded-frame.test.js`
- `DigitalFortress.Client/tests/theme.test.js`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/test/java/app/swick/digitalfortress/client/EmbeddedFrameTest.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/test/java/app/swick/digitalfortress/client/EmbeddedSiteActivityTest.kt`
- `DigitalFortress.Client/tests/android-plugin-config.test.js`
- `DigitalFortress.Client/tests/android-uiautomator2.test.js`
- `DigitalFortress.Client/tests/android-webview.test.js`
- `DigitalFortress.Client/smoke-linux.sh`
- `DigitalFortress.Client/smoke-windows.ps1`
- `.github/scripts/native-release.test.mjs`
- `.github/scripts/android-signing.test.mjs`
- `DigitalFortress.Client/src-tauri/onboarding/src/` — unit tests (`cargo test -p digital-fortress-onboarding`)
- `DigitalFortress.Client/src-tauri/session/src/` — unit tests with a mock IdP (`cargo test -p digital-fortress-session`)
- `DigitalFortress.Client/src-tauri/src/lib.rs` — embedded navigation policy and sign-out cancellation unit tests (`cargo test -p digitalfortressclient --lib`)
- `DigitalFortress.Client/src-tauri/session/tests/home_network.rs` — CIDR matching and boundary tests

### Code
- `DigitalFortress.Client/index.html`
- `DigitalFortress.Client/src/main.js`
- `DigitalFortress.Client/src/digital-fortress.js`
- `DigitalFortress.Client/src/sites.js`
- `DigitalFortress.Client/src/style.css`
- `DigitalFortress.Client/src/theme.css`
- `DigitalFortress.Client/src-tauri/onboarding/`
- `DigitalFortress.Client/src-tauri/session/`
- `DigitalFortress.Client/src-tauri/src/lib.rs` — Tauri commands and live subscription wiring
- `DigitalFortress.Client/src-tauri/src/embedded.rs`
- `DigitalFortress.Client/embedded-frame.html`
- `DigitalFortress.Client/src/embedded-frame.js`
- `DigitalFortress.Client/src/embedded-frame.css`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/EmbeddedFrame.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/EmbeddedSiteActivity.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/AndroidManifest.xml`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/` — Android WebView cookie clearing
- `DigitalFortress.AppHost/Authelia/configuration.yml` — `digital-fortress-native` redirect URIs
- `DigitalFortress.Client/vite.config.ts`
- `DigitalFortress.Client/src-tauri/`
- `DigitalFortress.Client/src-tauri/icon-source/` — concentric-walls mark SVG sources (also copied to `DigitalFortress.Web/wwwroot/icon.svg`) for `tauri icon`
- `DigitalFortress.Client/src-tauri/icons/` — generated desktop and Android launcher icons
- `DigitalFortress.Client/tests/adapters/`
- `.github/workflows/build.yaml`
- `.github/workflows/android.yaml`
- `.github/workflows/native-release.yaml`
- `.github/scripts/configure-android-signing.mjs`

## Architecture

**Purpose:** Package and verify the native client across desktop and Android:
onboarding, public-client sign-in, encrypted manifest cache, and site list.

**Key components:** Vite static page; Tauri v2 host and Rust bootstrap; shared
`digital-fortress-session` crate (OIDC/PKCE, keyring credentials, XChaCha20-Poly1305
cache); signed-in UI (`digital-fortress.js`, `sites.js`); shared Node E2E suite; Linux/Windows WebDriver and Android UI/WebView adapters; CI
smoke scripts.

## Spec Coverage

| Category | Spec IDs | Implemented | Deferred | Gaps |
|---|---|---:|---:|---:|
| Shell and configured verification | CLIENT-001, CLIENT-002, CLIENT-003, CLIENT-004, CLIENT-005 | 5 | 0 | Updated native UI E2E assertions remain unverified |
| Approved release packaging | CLIENT-006, CLIENT-007 | 2 | 0 | Hosted signing and platform builds remain unverified |
| Manual Digital Fortress URL onboarding | CLIENT-008 to CLIENT-013 | 6 | 0 | UI flow lacks E2E coverage; Android private-CA trust unsupported |
| Authenticated startup and manifest cache | CLIENT-014 to CLIENT-022, CLIENT-047 | 10 | 0 | Unit-tested against a mock IdP; Authelia and platform credential stores remain unverified |
| Optional well-known discovery | CLIENT-023 to CLIENT-026 | 4 | 0 | Native UI flow lacks end-to-end coverage |
| Onboarding presentation | CLIENT-027 to CLIENT-029 | 3 | 0 | Automated viewport, native UI, and screen-reader verification remain unverified |
| Version footer | CLIENT-030 to CLIENT-033, CLIENT-074 | 5 | 0 | Browser geometry regression covers alignment; native UI and device safe-area validation remain pending |
| Sign-in, encrypted cache, and site list | CLIENT-034 to CLIENT-040, CLIENT-042 to CLIENT-046 | 12 | 0 | Real Authelia, Android deep link/keystore, and native UI E2E remain unverified |
| Category navigation | CLIENT-041, CLIENT-048, CLIENT-049 | 3 | 0 | DOM regression covers drill-down, Back/focus, refresh membership, sign-out reset, and a mocked WebView history for platform back; Android device validation remains pending |
| Embedded site browsing | CLIENT-050 to CLIENT-054 | 5 | 0 | Host-side resolution, navigation policy, sign-out cleanup, and Android cookie bridge are implemented; Android build rerun, target webview, and device behavior remain unverified |
| Embedded navigation frame | CLIENT-063 to CLIENT-066 | 4 | 0 | Frontend and isolated Android Robolectric regressions pass after merging main; full Tauri Android APK rebuild and native-device validation pending |
| Android embedded return lifecycle | CLIENT-070 | 1 | 0 | Dedicated-activity regressions cover repeated return, original content, cookie retention, host close, and URL restrictions; native-device validation pending |
| Visual identity | CLIENT-055 to CLIENT-058 | 4 | 0 | Shared theme and Android frame contrast regressions pass; mocked-host dark/light screenshots predate the merge, and native WebView rendering and the CI Android icon copy remain unverified |
| Home-network presentation | CLIENT-059 to CLIENT-062 | 4 | 0 | Authenticated native UI and Windows/Android network detection remain unverified |
| Startup bootstrap | CLIENT-067 to CLIENT-069 | 3 | 0 | DOM tests cover delayed restoration, network-independent cached display, destinations, and errors; Android-device startup remains unverified |
| Live catalog subscription | CLIENT-078 to CLIENT-084 | 7 | 0 | Session-crate and DOM tests cover streaming, reconnects, invalidation, view ordering, and sign-out; Tauri event wiring and native devices unverified |
| Offline availability and persisted filtering | CLIENT-075 to CLIENT-077 | 3 | 0 | Rust and shared DOM regressions plus mocked-host toolbar checks pass; native-device validation pending |
| One-action connection | CLIENT-071 to CLIENT-073 | 3 | 0 | DOM regressions and browser geometry cover the compact form and automatic login handoff; real-provider and native-device validation remain pending |

**Traceability:** Android signing, ABI, versioning, and release workflow tests
cite the approved EARS IDs. CLIENT-014 to CLIENT-022, CLIENT-034 to CLIENT-039,
and CLIENT-047 are cited by `digital-fortress-session` unit tests (mock IdP, mock keyring)
and the Tauri commands; CLIENT-040 to CLIENT-046 are cited by `sites.test.js`,
`digital-fortress.js`, and `external.rs`. They remain `[ ]` until validated against
Authelia and on native targets. Onboarding unit tests cite CLIENT-008 to CLIENT-013,
CLIENT-023 to CLIENT-026, CLIENT-028 to CLIENT-029, and CLIENT-031 to
CLIENT-032; UI tests cite CLIENT-030, CLIENT-032, and CLIENT-033; the Tauri commands
and UI cite the applicable IDs at entry points. CLIENT-027 has been checked at
320 and 800 CSS pixels in a browser but has no automated viewport test.

CLIENT-074 is cited by the footer stylesheet and the shared native WebView
regression. That regression has been run in a browser with injected version
labels, including narrow, missing, and wrapped versions; native-device
verification remains pending.

CLIENT-041, CLIENT-048, and CLIENT-049 have DOM navigation regression coverage in
`sites.test.js`; CLIENT-049 relies on the Android host popping WebView history
(`canGoBack()`/`goBack()`) before exiting, which is not yet verified on a device. CLIENT-030's viewport-height shell was checked in a browser
at 320×640 and 800×600 with a mocked Tauri host, 120 sites, long details, and a
long onboarding error. The footer stayed within the viewport while content
scrolled. These checks do not establish native Android or safe-area behavior;
the requirements remain `[ ]` pending native-target validation.

CLIENT-050 to CLIENT-053 are implemented and cited at their owning UI, Rust
session, embedded-window, and Android plugin entry points. CLIENT-054 has a
configuration regression test for the distinct Android plugin namespace. UI
tests cover HTTPS-only availability and site-ID-only host calls; Rust tests cover
authorized-manifest lookup, exact-origin navigation, and rejection of insecure
identity-provider origins. The separate webview,
system-browser isolation, cookie clearing, and Android plugin still need
platform-level validation; the segment remains `MAPPED`.

The native-build repair fixed the insecure-origin `String`/`&str` compilation
error that failed every Linux, Windows, and Android CI build after the embedded
change merged, and scoped platform-only helpers so Android builds without
warnings. In isolated containers, `cargo test --locked -p digitalfortressclient
-p digital-fortress-onboarding -p digital-fortress-session` and debug and release `digitalfortressclient`
builds passed on Linux with DBus, GTK, and WebKitGTK development libraries, and
`cargo build --locked --package digitalfortressclient --target x86_64-linux-android
--features tauri/custom-protocol --lib` passed with NDK 27.3.13750724. Windows
compilation relies on CI. These checks do not validate embedded webview
behavior or Android cookie clearing.

CLIENT-056 and CLIENT-058 are cited by `sites.test.js`, `sites.js`, and
`digital-fortress.js`. CLIENT-055 is cited by `theme.css`, the Android frame,
`theme.test.js`, and `EmbeddedFrameTest.kt`; CLIENT-057 is cited in `index.html`
and `native-release.yaml`. App icons are regenerated with
`npx tauri icon icon-source/icon.json` from `DigitalFortress.Client/src-tauri`, and the
Android workflows copy `icons/android` into the generated project after
`tauri android init`. All four remain `[ ]` pending native-target checks.

CLIENT-059–062 are cited by the manifest/cache tests, CIDR matcher, Tauri
command, and UI tests. The pre-rebase Linux native WebDriver check invoked the
real Tauri network command; it did not exercise an authenticated catalog. The
network module was cross-compiled for Windows and Android before the rebase,
but their network detection and native foreground behavior remain unverified.

CLIENT-075–077 are cited by the manifest/cache, embedded-opening, shared UI,
and filter tests and entry points. Absent availability defaults to true;
offline cards retain details/guides but disable launches. Hide offline apps
defaults off, persists in WebView-local storage, reports storage failures,
combines with internal filtering, and reconciles removed destinations.
The shared UI tests also cover the saved offline filter after the one-action
Connect flow signs in and loads the catalog.
The toolbar was checked in a mocked-host browser at 320 CSS pixels and a wider
viewport before the theme update. After merging the theme, a 520 CSS pixel
dark preview covered the toolbar and offline details, and a token regression
checked switch boundaries in both themes. These checks do not establish
native-device keyboard or theme rendering.
These requirements remain `[ ]` pending native-target validation.

## Key Findings

CLIENT-067–069 are cited by the bootstrap HTML, style, startup routing, and
`sites.test.js`. The initial HTML hides onboarding and digital fortress views; startup
errors dismiss loading and remain visible. Frontend coverage does not establish
Android launch-theme or device rendering behavior.

1. The Rust host registers onboarding commands plus session startup, refresh,
   sign-in/cancel, sign-out, validated external opening, and app-version and
   saved-Digital Fortress-version commands
   (`DigitalFortress.Client/src-tauri/src/lib.rs`).
2. The Digital Fortress onboarding page presents a compact Connect form,
   asynchronous checking, and automatic save and browser sign-in (`DigitalFortress.Client/index.html`,
   `DigitalFortress.Client/src/main.js`, `DigitalFortress.Client/src/style.css`).
3. Without a usable OS credential store, the session falls back to memory
   only and the cache is not persisted (`credential_store()` in
   `DigitalFortress.Client/src-tauri/src/lib.rs`).

## Work Required

### Must Fix
1. Verify embedded sign-in, site-origin restrictions, and sign-out clearing on
   desktop and Android; Android WebView cookie clearing requires device or
   emulator validation.
2. Verify signed multi-ABI APK publication on a push with configured signing
   secrets; arm64 physical-device validation remains intentionally excluded.

### Should Fix
1. Validate sign-in (loopback and `digital-fortress:` redirects) against
   Authelia and the target platforms; the manifest API is implemented in identity-and-access
   (AUTH-008 to AUTH-016), but provider interoperability remains unvalidated.
2. Verify optional well-known discovery through the native UI on target
   platforms (CLIENT-023 to CLIENT-026).
3. Verify the refreshed onboarding layout and keyboard/screen-reader behavior
   on native targets (CLIENT-027 and CLIENT-028).
4. Verify home-network detection on Windows and Android and authenticated
   presentation and foreground checks on native targets (CLIENT-059–062).
5. Rebuild the full Tauri Android APK and verify system themes, contrast, and
   focus on native targets (CLIENT-055).

### Nice to Have
1. Review release packaging behavior on additional physical devices after the
   distribution pipeline is verified.
