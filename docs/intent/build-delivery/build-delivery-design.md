---
parent: high-level-design
prefix: DELIVERY
---
# Build and Delivery

## Context and Design Philosophy

This segment captures the repository's developer build, automated verification,
and artifact publishing paths. It includes the root .NET solution and web
frontend build coupling, cross-platform Tauri checks, and container/chart
release workflow. The documented workflow and configured jobs are distinguished
where they disagree.

## Build and Verification

The .NET solution includes AppHost, ServiceDefaults, Core, Kubernetes, Web, Web.Tests, Kubernetes.Tests, and the Native AOT regression executable AotSmokeTests. Shared target framework, language, and test-project settings live in `Directory.Build.props` and `Directory.Build.targets`.
Both frontends use Vite and strict TypeScript checking. They align their
TypeScript and Node typings versions and common strict compiler settings,
while retaining environment-specific browser and Node configurations.

Building the web project invokes npm dependency installation when needed and
then type-checks and bundles the frontend with Vite: development mode for
Debug, production otherwise. The build preserves the browser interop ES-module
exports and reconnect side effect, emits `wwwroot/dist/app.js`, `app.css`, and
font files, and retains development source maps and production console
removal. Before the SDK resolves project static web assets, the frontend target
refreshes the `wwwroot/dist/**` Content items from the current output. This
includes JavaScript, CSS, and fonts on the first build from a clean checkout
and removes stale evaluation-time items when the bundler cleans its output.
The Web watch command watches both type-checking and the development bundle.

The native client keeps its Vite development server and HTML entry points.
Main CI type-checks both frontends, builds and tests the solution, and lints
the Helm chart.

Client workflows build and smoke-test Linux and Windows desktop targets and
Android x86_64 debug APKs. Shared UI assertions use adapters and workflows
upload diagnostic artifacts. The native release workflow adds MinVer
versioning, Linux AppImages and Windows MSI installers for x86_64 and ARM64,
and a signed multi-ABI Android APK on pushes. Linux AppImages are built on
matching native-architecture runners; MSI bundles are built on matching
Windows runners because WiX MSI packaging is Windows-only. Desktop
Authenticode signing and full Digital Fortress integration are not covered.

### Native AOT server image

**Owner-approved 2026-12-04 (#145).** The server container is compiled with
Native AOT, following the approach the Aspire dashboard used for its Blazor
Interactive Server UI (microsoft/aspire#19565). `DigitalFortress.Web.csproj`
sets `PublishAot`, so ordinary builds, tests, and `aspire run` still use the
JIT. Publishing enables the configuration-binding and minimal API request
delegate source generators.

- **Base image.** Images use
  `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra`.
  The `-extra` variant keeps ICU and tzdata, so globalization behavior is
  unchanged.
- **Per-architecture compilation.** Native AOT cannot cross-compile between
  Linux architectures. The `server-image` matrix therefore publishes
  `linux-x64` on `ubuntu-24.04` and `linux-arm64` on `ubuntu-24.04-arm`. Each
  job writes an OCI image archive.
- **First-party code.** The web and Kubernetes projects use source-generated
  JSON metadata for their own payloads: problem details, the client manifest,
  native OIDC metadata, browser storage values, and `DigitalFortressSite`
  resources. These contexts come first in the HTTP JSON resolver chain.
- **Circuit interop.** Blazor circuits register the web and Fluent UI
  source-generated JSON contexts. The web context also includes `KeyCode[]`,
  as in Aspire's dashboard context, because Fluent UI's keyboard interop
  passes these arrays as object-typed arguments and its library context
  does not supply their array metadata. Keyboard arrays retain numeric enum
  values without relying on the reflection fallback.
- **Reflection fallback.** `JsonSerializerIsReflectionEnabledByDefault`
  remains enabled because KubernetesClient serializes with reflection.
  The watch adapter explicitly preserves the raw, generic Kubernetes-object,
  and status event envelopes and the generic object's metadata, which the
  compatibility watcher discovers through reflection. Removing the fallback
  is tracked in #146.
- **Framework trim gaps.** Blazor component registration and routed-component
  metadata gaps are suppressed at the narrowest member scope, with a
  justification. Routed pages and layouts are preserved with
  `DynamicDependency`. Blazor's antiforgery state's inherited persistent
  token property and the token's JSON metadata are also preserved, so
  interactive logout forms retain their prerendered antiforgery token.
- **Library warnings.** Warnings from ASP.NET Core Components, JSInterop,
  Fluent UI, KubernetesClient, and YamlDotNet are collapsed into one summary
  warning per assembly (`TrimmerSingleWarn`).
- **Warning gate.** `.github/scripts/aot-warnings.mjs` compares every distinct
  `IL` warning in the publish log with the reviewed allowlist
  `.github/aot-warnings.allow.txt`. Any warning not on the list fails the job
  and is printed. Changing the allowlist is a reviewed change.
- **Smoke test.** Before the archive is uploaded, each architecture job loads
  it into Docker configured with the containerd image store for OCI archive
  support. It starts the container in Development, with placeholder
  OIDC settings that do not require HTTPS metadata. It then verifies these
  things:
  - `/alive` returns 200.
  - `/_framework/blazor.web.js` is served anonymously.
  - `/dist/app.js` and `/dist/app.css` return anonymous HTTP 200 responses
    with JavaScript and CSS content types, without following redirects.
  - An unauthenticated `/api/manifest` returns 401 with
    `application/problem+json`.

  An authenticated Blazor circuit is out of scope because it requires an
  identity provider.

  Both architecture jobs also publish and run `DigitalFortress.AotSmokeTests`
  as a native executable. It exercises raw add/modify/delete events,
  bookmarks, and Status errors through the production watch adapter for all
  resource kinds, and restores Blazor's persisted antiforgery token through
  the same preservation metadata used by the server.

### Android emulator resilience

**Owner-approved 2026-11-30.** Hosted emulators can briefly lose their adb
connection under memory pressure. To reduce such failures without hiding
product defects, the Android workflow does three things:

- It gives the emulator 4 GB of RAM and a 576 MB VM heap.
- `android-smoke.sh` waits for adb to report the emulator as `device` and
  `sys.boot_completed=1` before each stage. It reconnects offline devices
  while waiting and fails after 120 seconds.
- The UiAutomator2 adapter retries WebDriver session creation once if the
  first attempt fails because adb reports the device as offline or missing.
  It waits for the same readiness before retrying. Other session errors,
  Appium startup failures, and test assertions are not retried. A retry is
  recorded in the adapter diagnostics.

## Change-Aware Verification

**Owner-approved 2026-11-29 (#45).** Pull requests run only the verification
jobs their changed files can affect. Pushes to `main` and `v*` tags, manual
dispatch, and any other event run every job, so publishing and the native
release gate keep validating complete builds. Selection happens at the job
level; workflows never use trigger path filters, so every workflow and its
aggregate check always run.

### Build, test, and publish dependency graph

```mermaid
flowchart LR
  SD[DigitalFortress.ServiceDefaults] --> W[DigitalFortress.Web .NET + npm frontend]
  CORE[DigitalFortress.Core] --> K[DigitalFortress.Kubernetes]
  CORE --> W
  K --> W
  W --> T[DigitalFortress.Web.Tests]
  K --> KT[DigitalFortress.Kubernetes.Tests]
  W --> KT
  SD --> AH[DigitalFortress.AppHost]
  W --> AH
  W --> C[Container image]
  CH[chart/] --> H[Helm chart]
  W -. csproj read by .-> RC[release-checks tests]
  CH --> RC
  GH[.github/workflows + scripts] --> RC
  CS[DigitalFortress.Client src, src-tauri, lockfiles] --> L[linux-client]
  CS --> WI[windows-client]
  CS --> A[android]
  CS --> NR[native release builds]
  SLN[slnx, csproj, global.json, Directory.Build.*] --> RI[native release-info MinVer]
  RI --> NR
  C --> P[publish: GHCR image + chart]
  H --> P
  L & WI & A & NR --> PR[native prerelease publisher]
```

Each workflow has a `changes` job that runs
`.github/scripts/ci-scope.mjs select`. On pull requests it diffs the merge
base with the head using rename detection and classifies every added,
modified, deleted, and both sides of every renamed path. Its outputs select
these jobs:

| Job (workflow) | Verifies |
|---|---|
| `server` (build) | .NET restore, build, test |
| `server-image` (build) | Per-architecture Native AOT container, warning gate, smoke test |
| `release-checks` (build) | Helm lint/template and `.github/scripts` tests |
| `linux-client` (build) | Rust crate tests, debug AppImage, smoke, shared UI tests |
| `windows-client` (build) | Debug executable, smoke, shared UI tests |
| `android` (android) | Debug APK, emulator smoke and shared UI tests |
| `release-info` (native) | Solution restore and MinVer version |
| `linux`, `windows` (native) | Versioned desktop release builds |
| `android` (native) | Signed Android release (push events only) |

### Change-to-job matrix

Rules are evaluated in order; the first matching rule decides a path. A
change selects the union of its paths' jobs. `server-image` is selected
whenever `server` is.

| Paths | Selected jobs |
|---|---|
| `.github/workflows/**`, `.github/scripts/**`, `global.json`, `Directory.Build.props`, `Directory.Build.targets`, `.gitattributes`, `.gitignore` | All jobs |
| `docs/**`, `.github/skills/**`, `README.md`, `developer.md`, `AGENTS.md`, `CLAUDE.md`, `.devcontainer/**`, `.vscode/**`, `renovate.json` | None (no CI job validates them) |
| `DigitalFortress.Web/DigitalFortress.Web.csproj` | `server`, `release-checks`, `release-info` |
| `DigitalFortress.slnx`, other `*.csproj` | `server`, `release-info` |
| `DigitalFortress.Web/**` (including `package*.json`, `ts/`, `css/`, `sites/`), `DigitalFortress.Web.Tests/**`, `DigitalFortress.Core/**`, `DigitalFortress.Kubernetes/**`, `DigitalFortress.Kubernetes.Tests/**`, `DigitalFortress.AotSmokeTests/**`, `DigitalFortress.ServiceDefaults/**`, `DigitalFortress.AppHost/**`, `aspire.config.json` | `server` |
| `chart/**` | `release-checks` |
| `DigitalFortress.Client/smoke-windows.ps1`, `DigitalFortress.Client/setup-webdriver-windows.ps1`, `DigitalFortress.Client/tests/adapters/windows-tauri.ts` | `windows-client` |
| `DigitalFortress.Client/smoke-linux.sh`, `DigitalFortress.Client/tests/adapters/linux-tauri.ts` | `linux-client`, `windows-client` (the Windows adapter imports the Linux adapter) |
| `DigitalFortress.Client/scripts/android-smoke.sh` | `android` and native `android` |
| `DigitalFortress.Client/tests/**` (shared suite and Android adapters, whose unit tests run on every platform) | `linux-client`, `windows-client`, `android` |
| Other `DigitalFortress.Client/**` (sources, `src-tauri/`, `package*.json`, `Cargo.*`, config) | All client jobs, `release-info`, and native builds |
| Any other path | All jobs |

Unknown paths, renamed or deleted workflow inputs, an unavailable comparison
base, or a failed diff select every job. Native `android` is additionally
limited to push events, as before.

### Aggregate required checks

Each workflow ends with an always-running `required` job that runs
`ci-scope.mjs gate` over the selection and the `needs` results. It fails when
the `changes` job did not succeed, a selected job did not succeed, or any job
failed or was cancelled. A job that is not selected must be skipped. Branch
protection therefore requires only these stable checks:
`Build and publish / required`, `Android debug smoke / required`, and
`Native client release builds / required`.

### Publishing safety

`publish` needs `changes`, `server`, `server-image`, `release-checks`, and `required`, runs
only on `main` or `v*` pushes, and additionally requires the selection to be
a full run. A skipped or failed prerequisite therefore prevents publishing.
The native prerelease publisher (#26) still requires all three workflows to
succeed for the pushed revision, and pushes always run their full job set.

## Publishing

The build workflow validates both Native AOT architecture images without
publishing on pull requests. `publish` pushes the exact archives that
`server-image` tested. Docker with the containerd image store loads each
archive and pushes it to a `<version>-linux-<arch>` staging tag. Each release
tag is then created with `docker buildx imagetools create` as one OCI index
that references both images. The result is verified to list `linux/amd64` and
`linux/arm64`. Main pushes publish a MinVer prerelease image and
chart plus the mutable `dev` image tag. Stable `vMAJOR.MINOR.PATCH` tags
publish the matching image and chart versions and the stable image aliases
`MAJOR.MINOR`, `MAJOR`, and `latest`. The chart's `appVersion` is the default
image tag.

The native publisher observes completion of the main build, Android debug,
and native release workflows. All three must have succeeded for the same
source revision before publication. Main pushes create an immutable prerelease
for each MinVer version; stable version tags create immutable GitHub Releases.
The release display name is exactly the MinVer semantic version shared by the
verified native artifacts, including any prerelease suffix. A prerelease uses
the bare MinVer version as its Git tag, while a stable release uses its
`vMAJOR.MINOR.PATCH` source tag. The bare prerelease tags do not match the
project's `v` MinVer tag prefix and therefore do not change subsequent version
calculations.
Release assets include four desktop binaries and one signed dual-ABI Android
APK from a single successful native workflow run and attempt, with
architecture-qualified names, checksums, and build/run provenance.

**Owner-approved 2026-11-30.** The publisher runs from `main`, but it gates
earlier source revisions whose native workflow may have used a different
product prefix. It therefore lists the selected native run's artifacts and,
for each target, selects the single unexpired artifact named
`<prefix>-client-<os>-<architecture>-<sha>-attempt-<attempt>`. The prefix may
be any lowercase slug. If no artifact or more than one artifact matches, the
publisher fails without modifying releases. Published asset names are
unaffected and still follow the current naming rule.

**Owner-approved release presentation:** Asset filenames include the verified
MinVer version and a compact `b<run-number>.<attempt>` suffix instead of the
full commit and GitHub run ID. For example,
`digital-fortress-client-linux-x86_64-0.0.0-alpha.0.158-b67.1.AppImage` identifies
the Linux x86_64 build from native workflow run number 67, attempt 1. The
checksum and provenance filenames use the same version and suffix. The full
commit, run ID, run number, attempt, original artifacts, and toolchains remain
in the provenance; the release notes retain the full source commit and link
each verification workflow by name.

Release notes explain which download matches each platform, the signing and
runtime prerequisites, the build suffix, and the Android test limitation.
They describe the client's current ability to check and save a Digital Fortress address
without implying that sign-in or the site catalog is implemented. They also
explain how to compare a downloaded file with the CI-generated checksums and
identify the provenance file.

Publishing uses a draft until every asset is uploaded. An interrupted draft
may be retried only with the same native run and attempt; a draft belonging to
another run must be inspected and removed manually before retrying. Native
builds retried after failure must rerun all jobs so that the required desktop
and Android artifacts come from the same attempt. Publisher runs for the same
source revision and ref are serialized; distinct revisions may publish
concurrently. Desktop packages are unsigned and their platform prerequisites
and limitations must be disclosed. The workflow implementation and local
tests are present; hosted GHCR, signing, and release execution have not yet
been verified.

## Approved Release Policy

The policy separates development artifacts from stable releases.
All OCI tags omit the leading `v` and use the exact version computed by MinVer.

- A successful push to `main` publishes the versioned MinVer prerelease image
  and chart, plus a mutable `dev` image tag. The chart's `version` and
  `appVersion` use that MinVer version, and its default image tag is
  `appVersion`. Main builds do not update `latest` or stable floating tags.
- A stable `vMAJOR.MINOR.PATCH` tag publishes the matching MinVer image and
  chart versions. The image also receives `MAJOR.MINOR`, `MAJOR`, and `latest`
  tags. Other tags, including semantic prerelease tags, do not advance these
  stable aliases. The intended first stable tag is `v0.1.0`.
- The image is published as one OCI multi-platform manifest for `linux/amd64`
  and `linux/arm64`, for both stable and development channels.
- Main pushes create one native prerelease per MinVer version, tagged with the
  bare version and containing Linux AppImages and Windows MSIs for x86_64 and
  ARM64, plus a signed Android APK. A stable tag creates an immutable GitHub
  Release with the same artifact set. Both paths require the build, Android
  debug, and native release workflows to succeed for the same source revision
  before publishing. Release assets include checksums and provenance. Pull
  requests, manual runs, and pushes to other branches do not publish native
  releases.
- Android release builds use the repository secrets
  `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, and
  `ANDROID_KEY_ALIAS`. The key password is the same as the keystore password.
  The APK contains `arm64-v8a` and `x86_64`; CI inspects both native libraries
  and retains the x86_64 emulator smoke test. No physical-device check is
  required, and release notes must state that arm64 has not been device-tested.
  Android `versionName` follows MinVer; `versionCode` uses the native workflow
  run number so successive APK builds have increasing codes.
- Windows MSI packages remain unsigned; users may see SmartScreen warnings.
  The MSI uses Tauri's `downloadBootstrapper` WebView2 mode, which requires an
  internet connection if the runtime is not already installed. Linux AppImage
  remains the only supported Linux package; Flatpak is deferred. Register
  `digital-fortress://` on Windows and Linux desktop packages; opening a link
  only launches the app and does not process the URL. Desktop auto-updates are
  out of scope; users obtain releases manually from GitHub. On Android, check
  GitHub Releases at launch and prompt when a newer release exists in the
  selected channel. Stable is the default channel and prereleases are opt-in.
  Document these installation, runtime, signing, and update limitations.

The Android signing adapter preserves the imports emitted by Tauri and adds
`import java.util.Properties` only when the generated script lacks it. Its
injected signing block uses the simple `Properties` name and reads the file
with Kotlin's `inputStream()` rather than `FileInputStream`. Duplicate imports
are ambiguous in Kotlin, and fully qualified `java.*` names do not compile
inside the Android Gradle plugin's `android {}` block, where `java` resolves
to a Gradle extension rather than the package. The signing credentials,
Android toolchain, and APK targets are unchanged.

The publisher serializes attempts for the same source revision and ref,
uploads and verifies all assets on a draft, and only then publishes it.
Different revisions may publish concurrently so GitHub's concurrency queue
cannot replace a pending release for another commit. A published release is
never replaced: rebuilding the same MinVer version for the same commit leaves
its release unchanged. A version tag pointing to another commit, a release
with a conflicting channel, or an interrupted draft from a different native
run or attempt fails closed. Older and newer successful main runs have
separate tags and cannot overwrite each other's releases. Existing releases,
including the legacy rolling `dev` release, remain untouched.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Frontend toolchain | Vite and strict TypeScript checking for Web and the native client; the Web bundle remains part of the .NET build. | Keep separate bundlers; use one toolchain that replaces the client's Tauri dev server. | One bundler reduces tooling divergence while preserving Tauri development and Web's generated static-asset contract. |
| Client verification | Platform-specific smoke and WebDriver/UI adapters share assertions. **[inferred]** | One platform or fully separate test suites. | CI and `DigitalFortress.Client/tests/` configure adapters across targets. |
| Publishing trigger | Publish only on successful pushes to branch/tag triggers. **[inferred]** | Publish PR artifacts or manual-only releases. | Workflow conditions gate GHCR writes to pushes. |
| Change-aware CI | **Owner-approved:** pull requests select jobs from changed paths in a tested script; pushes and manual dispatch run everything; each workflow reports one aggregate `required` check. | Workflow-level `paths` filters; merging Android into the build workflow; consolidating projects. | Path filters leave required checks pending, and merging workflows would change the native publisher's gate. Existing project boundaries already separate server, chart, and client inputs. |
| Transient Android failures | **Owner-approved:** more emulator memory, a device-readiness wait before each stage, and one session-creation retry limited to adb device-offline errors. | Rerun whole jobs or test stages; workflow retry wrappers; manual reruns only. | Retries limited to infrastructure setup do not mask assertion failures and keep the publisher gate meaningful. |
| Native artifact discovery | **Owner-approved:** discover each target's artifact from the native run by suffix and require exactly one match. | Check out the triggering revision; hard-code the current prefix; accept a list of historical prefixes. | Running the latest trusted publisher still works for revisions built before a product rename. |
| Server runtime | **Owner-approved 2026-12-04 (#145):** Native AOT on `runtime-deps:11.0-resolute-chiseled-extra`, compiled on native x64 and arm64 runners and merged into one OCI index; scoped suppressions plus an allowlist gate. | JIT on the `aspnet` image; QEMU or cross-compiled arm64; a non-`extra` base image; `KubernetesClient.Aot` now. | Faster startup, lower memory, and a smaller base image. Native runners avoid unsupported cross-OS/architecture AOT. The allowlist makes every new trim gap a reviewed decision. KubernetesClient.Aot is explored separately (#146). |
| Release channels | **Owner-approved:** main publishes an immutable native prerelease for each MinVer version and a rolling `dev` container image; stable SemVer tags publish immutable versioned artifacts and stable container aliases. | Point `latest` at main; retain one rolling native prerelease. | Separates deployable stable versions from CI output while making development releases individually discoverable. |
| Desktop packaging | **Owner-approved for #192:** Tauri MSI for Windows x86_64 and ARM64, built on matching Windows runners, using `downloadBootstrapper`; unsigned for now. Linux AppImage remains supported and Flatpak is deferred. Register `digital-fortress://` on desktop. | NSIS, MSIX, signed MSI, or Flatpak as the current Linux format. | The MSI is the selected Windows installer; native Windows runners avoid unproven cross-compilation. Unsigned packages and WebView2 network requirements must be disclosed. |
| Native update channels | **Owner-approved:** stable is the default channel; users may opt into prereleases. Android checks GitHub Releases on launch and prompts when a newer release exists in the selected channel. Automatic desktop updates remain out of scope. | Prereleases as the default; no prerelease access. | Keeps stable releases as the expected path while preserving an opt-in preview path. Updater keys and hosting are deferred until automatic desktop updates are in scope. |

## Open Questions & Future Decisions

### Deferred

1. Resolved 2026-11-27: the image, Docker example, and chart all use container
   port 8080.
2. README refers to `DigitalFortress.Web/TypeScript/`, while current sources are
   `DigitalFortress.Web/ts/`.
3. Root `AGENTS.md` says .NET 10 and no test projects, contrary to `global.json`,
   project files, and `DigitalFortress.Web.Tests/`.
4. Android x86_64 is emulator-smoke-tested and arm64 libraries are inspected;
   no physical-device testing is required or claimed.
5. Successful GHCR publication and package permissions are not exercised by
   pull-request validation.
6. Android signing-secret availability, multi-ABI packaging, and APK update
   behavior need hosted-run verification before the first signed APK is
   published.

## References

- HLD: `docs/high-level-design.md` — Success Metrics and System Design
- EARS: `docs/intent/build-delivery/build-delivery-specs.md`
- Solution and project builds: `DigitalFortress.slnx`, `global.json`,
  `Directory.Build.props`, `Directory.Build.targets`,
  `DigitalFortress.Web/DigitalFortress.Web.csproj`, `DigitalFortress.Web/package.json`
- CI workflows: `.github/workflows/build.yaml`,
  `.github/workflows/android.yaml`, `.github/workflows/native-release.yaml`
- Release orchestration and policy: `.github/workflows/prerelease.yaml`,
  `.github/scripts/release-policy.mjs`, `.github/scripts/prerelease.mjs`,
  `.github/scripts/configure-android-signing.mjs`
- CI job selection and aggregate gates: `.github/scripts/ci-scope.mjs`
- Release tests: `.github/scripts/*.test.mjs`
- Client tests and scripts: `DigitalFortress.Client/tests/`,
  `DigitalFortress.Client/scripts/android-smoke.sh`,
  `DigitalFortress.Client/smoke-linux.sh`,
  `DigitalFortress.Client/smoke-windows.ps1`,
  `DigitalFortress.Client/setup-webdriver-windows.ps1`
- Developer environment and dependency updates: `.devcontainer/`,
  `renovate.json`
- User-facing build and publishing documentation: `README.md`,
  `chart/README.md`
