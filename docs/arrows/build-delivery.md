# Arrow: Build and Delivery

Repository build, CI verification, container/chart publishing, and native
client test automation.

## Status

**MAPPED** — first reconstructed 2026-11-27. Approved release behavior is
implemented in workflows and publisher code; hosted release-path verification
remains pending.

## References

### HLD
- `docs/high-level-design.md` — Success Metrics and System Design

### LLD
- `docs/intent/build-delivery/build-delivery-design.md`

### EARS
- `docs/intent/build-delivery/build-delivery-specs.md` — 31 specs

### Tests
- Server tests invoked by `.github/workflows/build.yaml`
- Client tests: `DigitalFortress.Client/tests/`
- Release workflow tests: `.github/scripts/*.test.mjs`
- CI selection and aggregate gate tests: `.github/scripts/ci-scope.test.mjs`
- Smoke scripts: `DigitalFortress.Client/smoke-linux.sh`,
  `DigitalFortress.Client/smoke-windows.ps1`,
  `DigitalFortress.Client/scripts/android-smoke.sh`

### Code
- `.github/workflows/build.yaml`
- `.github/workflows/android.yaml`
- `.github/workflows/native-release.yaml`
- `.github/workflows/prerelease.yaml`
- `.github/scripts/release-policy.mjs`
- `.github/scripts/ci-scope.mjs`
- `.github/scripts/prerelease.mjs`
- `.github/scripts/configure-android-signing.mjs`
- `chart/`
- `DigitalFortress.Web/DigitalFortress.Web.csproj`
- `DigitalFortress.Web/package.json`
- `DigitalFortress.Client/package.json`
- `.devcontainer/`
- `README.md`

## Architecture

**Purpose:** Verify server, chart, container, and native-client changes and
publish server artifacts on configured push triggers.

**Key components:** .NET/npm build integration; xUnit server suite; cross-OS
Tauri jobs; Android emulator workflow; container packaging validation; GHCR
multi-architecture image and OCI chart publication; versioned native
prereleases and stable releases; devcontainer toolchain.

## Spec Coverage

| Category | Spec IDs | Implemented | Deferred | Gaps |
|---|---|---:|---:|---:|
| Web build, CI, client checks, publishing, devcontainer | DELIVERY-001, DELIVERY-002, DELIVERY-003, DELIVERY-004, DELIVERY-005, DELIVERY-006, DELIVERY-007 | 7 | 0 | 0 known configuration gaps |
| Approved release channels and packaging | DELIVERY-008, DELIVERY-009, DELIVERY-010, DELIVERY-011, DELIVERY-012, DELIVERY-013, DELIVERY-014, DELIVERY-015, DELIVERY-016, DELIVERY-017, DELIVERY-018 | 11 | 0 | Hosted publishing remains unverified |
| Generated Android signing compatibility | DELIVERY-019 | 1 | 0 | Verified against the Tauri 2.12.6 template with Gradle 9.6.1 and AGP 9.3.1 locally; hosted APK build pending |
| Release titles, filenames, and notes | DELIVERY-020, DELIVERY-021, DELIVERY-022 | 3 | 0 | Updated presentation and hosted publication remain unverified |
| Change-aware PR checks and aggregate gates | DELIVERY-023, DELIVERY-024, DELIVERY-025, DELIVERY-026, DELIVERY-027, DELIVERY-028 | 6 | 0 | Locally tested; hosted partial-selection PRs and required-check rulesets unverified |
| Android emulator resilience | DELIVERY-029, DELIVERY-030 | 2 | 0 | Configuration and retry logic locally tested; hosted emulator behavior unverified |
| Native artifact discovery | DELIVERY-031 | 1 | 0 | Locally tested, including pre-rename artifact prefixes; hosted publication unverified |

**Traceability:** Release policy, publisher, workflow, Android signing, and
Helm default tests cite their EARS IDs. Hosted GHCR, GitHub Release, and
Android signing execution remain unverified.
The release-presentation tests cover versioned names, checksums, notes,
immutable reruns, interrupted drafts, and version collisions. The signing
adapter and regression tests cite DELIVERY-019 and cover generated
scripts with and without a `Properties` import, rejecting duplicate imports and
fully qualified `java.*` references inside `android {}`.

## Key Findings

1. Pull requests validate affected builds, tests, multi-architecture container
   packaging, and Helm lint; main and stable-tag pushes publish GHCR artifacts
   (`.github/workflows/build.yaml`).
2. Separate workflows exercise Linux/Windows desktop and Android debug client
   targets (`.github/workflows/build.yaml` client jobs,
   `.github/workflows/android.yaml`).
3. Workflow and Android script adapter values appear inconsistent with
   `DigitalFortress.Client/tests/adapters/`; this requires execution to confirm.
4. Pull requests select jobs from changed paths; each workflow reports one
   aggregate `required` check, and pushes run every job
   (`.github/scripts/ci-scope.mjs`).

## Work Required

### Must Fix
1. Verify the first GHCR and native release publication after merge, including
   Android signing secrets and stable-tag channel selection.

### Should Fix
1. Verify hosted docs-only, partial, and full PR selections, then require the
   three aggregate `required` checks in the `main` ruleset.
2. Verify the client adapter paths in CI and Android smoke tests.
3. Verify GHCR package permissions after merge; PR validation cannot exercise
   registry writes.

### Nice to Have
1. Add a machine-checkable spec citation/coherence check after the mapped
   specifications are reviewed.
