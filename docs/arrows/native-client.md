# Arrow: Native Client

Tauri desktop/mobile shell and its platform-adapted smoke and UI verification.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#109](https://github.com/twsouthwick/portal/issues/109). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — Approach and System Design

### LLD
- `docs/intent/native-client/native-client-design.md`

### EARS
- `docs/intent/native-client/native-client-specs.md`

### Tests
- `DigitalFortress.Client/tests/client.test.ts`
- `DigitalFortress.Client/tests/desktop-tauri.test.ts`
- `DigitalFortress.Client/tests/header-layout.ts`
- `DigitalFortress.Client/tests/adapters/types.ts` — shared adapter interface
- `DigitalFortress.Client/tests/source.ts` — loads frontend TypeScript sources as JavaScript for VM-based tests
- `DigitalFortress.Client/tests/onboarding.test.ts`
- `DigitalFortress.Client/tests/sites.test.ts` — catalog focus and live-update behavior
- `DigitalFortress.Client/tests/embedded-frame.test.ts`
- `DigitalFortress.Client/tests/theme.test.ts`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/test/java/app/swick/digitalfortress/client/EmbeddedFrameTest.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/test/java/app/swick/digitalfortress/client/EmbeddedSiteViewerTest.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/test/java/app/swick/digitalfortress/client/PrivatePreviewProtectionTest.kt`
- `DigitalFortress.Client/tests/android-plugin-config.test.ts`
- `DigitalFortress.Client/tests/android-uiautomator2.test.ts`
- `DigitalFortress.Client/tests/android-webview.test.ts`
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
- `DigitalFortress.Client/src/main.ts`
- `DigitalFortress.Client/src/digital-fortress.ts`
- `DigitalFortress.Client/src/native-host.ts` — typed Tauri command and event boundary
- `DigitalFortress.Client/src/catalog-focus.ts` — preserves catalog action focus across updates
- `DigitalFortress.Client/src/profile-controller.ts` — account preferences and personal-site state
- `DigitalFortress.Client/src/catalog-navigation.ts` — browser-history state for catalog navigation
- `DigitalFortress.Client/src/catalog-renderer.ts` — catalog grid and details rendering
- `DigitalFortress.Client/src/dom.ts` — shared DOM element construction
- `DigitalFortress.Client/src/sites.ts`
- `DigitalFortress.Client/src/types.ts` — frontend types for host command and event payloads
- `DigitalFortress.Client/src/globals.d.ts`
- `DigitalFortress.Client/tsconfig.json`, `DigitalFortress.Client/tsconfig.node.json` — strict type-checking (`npm run typecheck`)
- `DigitalFortress.Client/src/style.css`
- `DigitalFortress.Client/src/theme.css`
- `DigitalFortress.Client/src-tauri/onboarding/`
- `DigitalFortress.Client/src-tauri/session/`
- `DigitalFortress.Client/src-tauri/src/lib.rs` — Tauri commands and live subscription wiring
- `DigitalFortress.Client/src-tauri/src/embedded.rs`
- `DigitalFortress.Client/embedded-frame.html`
- `DigitalFortress.Client/src/embedded-frame.ts`
- `DigitalFortress.Client/src/embedded-frame.css`
- `DigitalFortress.Client/src/open-tabs.ts` — shared trusted tab-overview controls
- `DigitalFortress.Client/src/open-tabs.css`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/EmbeddedFrame.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/EmbeddedSiteViewer.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/PrivatePreviewProtection.kt`
- `DigitalFortress.Client/src-tauri/embedded-cookie-clear/android/src/main/java/app/swick/digitalfortress/client/TabOverview.kt`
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
cache); the `digital-fortress.ts` composition root with focused profile, navigation,
rendering, DOM, focus, and typed native-host modules; shared Node E2E suite;
Linux/Windows WebDriver and Android UI/WebView adapters; CI smoke scripts.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| Shell and configured verification | CLIENT-001, CLIENT-002, CLIENT-003, CLIENT-004, CLIENT-005 |
| Approved release packaging | CLIENT-006, CLIENT-007 |
| Manual Digital Fortress URL onboarding | CLIENT-008 to CLIENT-013 |
| Authenticated startup and manifest cache | CLIENT-014 to CLIENT-022, CLIENT-047 |
| Optional well-known discovery | CLIENT-023 to CLIENT-026 |
| Onboarding presentation | CLIENT-027 to CLIENT-029 |
| Versions | CLIENT-030 to CLIENT-033, CLIENT-074 |
| Sign-in, encrypted cache, and site list | CLIENT-034 to CLIENT-040, CLIENT-042 to CLIENT-046 |
| Shared catalog header | CLIENT-085 |
| Settings page and personal-site management | CLIENT-086, CLIENT-122 |
| Direct catalog launch | CLIENT-090 to CLIENT-092 |
| Category navigation | CLIENT-041, CLIENT-048, CLIENT-049 |
| Adaptive browsing layout and preference | CLIENT-093, CLIENT-094 |
| Embedded site browsing | CLIENT-050 to CLIENT-054 |
| Embedded navigation frame | CLIENT-063 to CLIENT-066, CLIENT-087 to CLIENT-088, CLIENT-095 to CLIENT-097, CLIENT-122 to CLIENT-124 |
| Open website tabs and restart restoration | CLIENT-125 to CLIENT-135, CLIENT-144, CLIENT-145 |
| Hidden private mode | CLIENT-136 to CLIENT-142 |
| Android private-mode system previews | CLIENT-146 to CLIENT-149 |
| Android embedded return lifecycle | CLIENT-070 |
| Visual identity | CLIENT-055 to CLIENT-058 |
| Home-network presentation | CLIENT-059 to CLIENT-062 |
| Startup bootstrap | CLIENT-067 to CLIENT-069 |
| Offline availability and persisted filtering | CLIENT-075 to CLIENT-077 |
| One-action connection | CLIENT-071 to CLIENT-073 |
| Live catalog subscription | CLIENT-078 to CLIENT-084 |
| Connectivity banner and home-network context | CLIENT-101 to CLIENT-104 |
| Native session continuity | CLIENT-105, CLIENT-106 |
| Server-backed user profile | CLIENT-098 to CLIENT-100, CLIENT-107 to CLIENT-116 |
| Live profile subscription | CLIENT-117 to CLIENT-121 |
| Catalog focus during live updates | CLIENT-143 |
| Android release update prompt and desktop URL scheme | CLIENT-150, CLIENT-151 |

## Key Findings

CLIENT-067–069 are cited by the bootstrap HTML, style, startup routing, and
`sites.test.ts`. The initial HTML hides onboarding and digital fortress views; startup
errors dismiss loading and remain visible.

1. The Rust host registers onboarding commands plus session startup, refresh,
   sign-in/cancel, sign-out, validated external opening, and app-version and
   saved-Digital Fortress-version commands
   (`DigitalFortress.Client/src-tauri/src/lib.rs`).
2. The Digital Fortress onboarding page presents a compact Connect form,
   asynchronous checking, and automatic save and browser sign-in (`DigitalFortress.Client/index.html`,
   `DigitalFortress.Client/src/main.ts`, `DigitalFortress.Client/src/style.css`).
3. Without a usable OS credential store, the session falls back to memory
   only and the cache is not persisted (`credential_store()` in
   `DigitalFortress.Client/src-tauri/src/lib.rs`).
