# Arrow: Build and Delivery

Repository build, CI verification, container/chart publishing, and native
client test automation.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#25](https://github.com/twsouthwick/portal/issues/25). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — Success Metrics and System Design

### LLD
- `docs/intent/build-delivery/build-delivery-design.md`

### EARS
- `docs/intent/build-delivery/build-delivery-specs.md` — 40 specs

### Tests
- Server tests invoked by `.github/workflows/build.yaml`
- `DigitalFortress.AotSmokeTests/Program.cs` — native watch decoding and
  antiforgery persistence regressions
- `DigitalFortress.Web.Tests/DigitalFortressExperienceTests.cs` — reflection-free
  circuit serialization of Fluent UI keyboard arrays (DELIVERY-036)
- Client tests: `DigitalFortress.Client/tests/`
- Frontend build contract: `DigitalFortress.Web/frontend-build.test.mjs`
- Release workflow tests: `.github/scripts/*.test.mjs`
- CI selection and aggregate gate tests: `.github/scripts/ci-scope.test.mjs`
- Native AOT warning-gate tests: `.github/scripts/aot-warnings.test.mjs`
- Native AOT warning parser and reviewed allowlist:
  `.github/scripts/aot-warnings.mjs`, `.github/aot-warnings.allow.txt`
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
- `.github/scripts/aot-warnings.mjs`
- `.github/aot-warnings.allow.txt`
- `chart/`
- `DigitalFortress.Web/DigitalFortress.Web.csproj`
- `DigitalFortress.Web/Services/WebJsonContext.cs`
- `DigitalFortress.Web/AntiforgeryRoots.cs`
- `DigitalFortress.AotSmokeTests/DigitalFortress.AotSmokeTests.csproj`
- `DigitalFortress.Kubernetes/KubernetesJsonContext.cs`
- `DigitalFortress.Web/package.json`
- `DigitalFortress.Web/vite.config.mts`
- `DigitalFortress.Client/package.json`
- `DigitalFortress.Client/vite.config.ts`
- `.devcontainer/`
- `README.md`

## Architecture

**Purpose:** Verify server, chart, container, and native-client changes and
publish server artifacts on configured push triggers.

**Key components:** .NET/npm build integration; xUnit server suite; cross-OS
Tauri jobs; Android emulator workflow; Native AOT container builds on native
x64 and arm64 runners with an IL warning gate and container smoke tests; GHCR
multi-architecture image and OCI chart publication; versioned native
prereleases and stable releases; devcontainer toolchain.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| Web build, CI, client checks, publishing, devcontainer | DELIVERY-001, DELIVERY-002, DELIVERY-003, DELIVERY-004, DELIVERY-005, DELIVERY-006, DELIVERY-007 |
| Approved release channels and packaging | DELIVERY-008, DELIVERY-009, DELIVERY-010, DELIVERY-011, DELIVERY-012, DELIVERY-013, DELIVERY-014, DELIVERY-015, DELIVERY-016, DELIVERY-017, DELIVERY-018 |
| Generated Android signing compatibility | DELIVERY-019 |
| Release titles, filenames, and notes | DELIVERY-020, DELIVERY-021, DELIVERY-022 |
| Desktop release packaging and runtime verification | DELIVERY-039, DELIVERY-040 |
| Change-aware PR checks and aggregate gates | DELIVERY-023, DELIVERY-024, DELIVERY-025, DELIVERY-026, DELIVERY-027, DELIVERY-028 |
| Android emulator resilience | DELIVERY-029, DELIVERY-030 |
| Native artifact discovery | DELIVERY-031 |
| Native AOT server images | DELIVERY-032, DELIVERY-033, DELIVERY-034, DELIVERY-035, DELIVERY-036 |
| Shared frontend toolchain | DELIVERY-037, DELIVERY-038 |

## Key Findings

1. Pull requests validate affected builds, tests, per-architecture Native AOT
   container builds and smoke tests, and Helm lint; main and stable-tag pushes publish GHCR artifacts
   (`.github/workflows/build.yaml`).
2. Separate workflows exercise Linux/Windows desktop and Android debug client
   targets (`.github/workflows/build.yaml` client jobs,
   `.github/workflows/android.yaml`).
3. Workflow and Android script adapter values appear inconsistent with
   `DigitalFortress.Client/tests/adapters/`; this requires execution to confirm.
4. Pull requests select jobs from changed paths; each workflow reports one
   aggregate `required` check, and pushes run every job
   (`.github/scripts/ci-scope.mjs`).
