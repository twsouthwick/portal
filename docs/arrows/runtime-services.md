# Arrow: Local Runtime and Service Defaults

Application startup, Aspire development topology, and shared runtime defaults.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#110](https://github.com/twsouthwick/portal/issues/110). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — System Design

### LLD
- `docs/intent/runtime-services/runtime-services-design.md`

### EARS
- `docs/intent/runtime-services/runtime-services-specs.md` — RUNTIME-001–RUNTIME-010 (10 specs)

### Tests
- Runtime and OIDC behavior: `DigitalFortress.Web.Tests/AuthenticationTests.cs`
- Production health and security headers: `DigitalFortress.Web.Tests/OperationalSecurityTests.cs`
- Kubernetes Data Protection keys: `DigitalFortress.Kubernetes.Tests/KubernetesDataProtectionXmlRepositoryTests.cs`
- No dedicated AppHost or ServiceDefaults tests were found.

### Code
- `DigitalFortress.AppHost/`
- `DigitalFortress.ServiceDefaults/`
- `DigitalFortress.Web/Program.cs`
- `DigitalFortress.Kubernetes/KubernetesDataProtectionExtensions.cs`
- `DigitalFortress.Web/DigitalFortress.Web.csproj`
- `.devcontainer/`
- `global.json`
- `DigitalFortress.slnx`

## Architecture

**Purpose:** Compose DigitalFortress.Web and local identity services for development,
and provide shared observability, service-discovery, resilience, and health
defaults.

**Key components:** Aspire AppHost and Authelia configuration; two web profiles;
application startup; ServiceDefaults; SDK/solution and development-container
configuration.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| AppHost, defaults, health, SDK, key storage, security headers | RUNTIME-001, RUNTIME-002, RUNTIME-003, RUNTIME-004, RUNTIME-005, RUNTIME-006, RUNTIME-007, RUNTIME-008, RUNTIME-009, RUNTIME-010 |

## Key Findings

1. Aspire starts Authelia and `media`/`admin` instances of the web project
   (`DigitalFortress.AppHost/AppHost.cs`, `DigitalFortress.AppHost/AutheliaResource.cs`).
2. Shared defaults configure telemetry, discovery, resilience, and status-only
   readiness/liveness endpoints (`DigitalFortress.ServiceDefaults/Extensions.cs:20-47,109-129`).
3. Data-protection keys use a temporary-directory path unless a Kubernetes
   Secret is configured; the chart enables the Secret-backed repository by
   default (`DigitalFortress.Web/Program.cs`, `DigitalFortress.Kubernetes/KubernetesDataProtectionXmlRepository.cs`).
