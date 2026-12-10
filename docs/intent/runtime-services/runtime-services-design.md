---
parent: high-level-design
prefix: RUNTIME
---
# Local Runtime and Service Defaults

## Context and Design Philosophy

This segment covers application startup and the local Aspire topology that
supports development. `DigitalFortress.AppHost` runs the same web project in two named
profiles and starts a development identity provider. `DigitalFortress.ServiceDefaults`
provides reusable telemetry, health, discovery, and resilience registration.

## Application Composition

`DigitalFortress.Web/Program.cs` composes Blazor Interactive Server, OIDC, authorization,
browser services, Digital Fortress providers, static assets, and content routes. The
project uses the .NET SDK pinned by `global.json` (11.0.100) and targets
`net11.0`.

`DigitalFortress.AppHost` starts Authelia with local-only configuration, a mounted .NET
development certificate and signing key, and Aspire secret parameters. It
starts `media` and `admin` web processes with the same HTTPS OIDC issuer and
client settings; both wait for Authelia's HTTPS health check. Containerized
Digital Fortress clients require additional host routing and certificate trust, as
documented in `developer.md`.

## Shared Defaults

The service-defaults extension configures OpenTelemetry, service discovery,
HTTP resilience, and health checks. Health and alive endpoints are mapped in
every environment. `/health` reports readiness from registered checks;
`/alive` reports only the process liveness check. Both endpoints are anonymous
and return status without check details so Kubernetes can probe them without
credentials. Application data-protection keys are stored under the temporary
directory by default. The Helm chart opts into a key-ring repository by
default, storing key XML in a namespaced Kubernetes Secret through the
Kubernetes API. The application retains temporary-directory storage when no
Secret is configured, including production deployments outside the chart and
explicit chart opt-outs.

By default, the chart creates an empty Secret with a stable release-derived
name, configures the application to use it, and grants access only to that
Secret. The Secret is retained on Helm uninstall so the key ring survives
release removal; the chart skips rendering it when it already exists, allowing
safe reinstall. Operators may opt out or point the chart at an externally
managed Secret instead. The operator must enable Kubernetes encryption at rest.
Once configured, storage errors must remain visible and must not fall back to
instance-local temporary storage. All replicas retain the same Data Protection
application name and read the shared key ring.

Each Kubernetes Secret read and write made by the Data Protection XML
repository is proposed to have a 30-second timeout. Cancellation or API failure
is logged and surfaced to Data Protection; configured storage never falls back
to local keys.

The web pipeline applies configurable baseline security headers to page,
static-asset, and mapped-content responses: `X-Content-Type-Options:
nosniff`, `Referrer-Policy: strict-origin-when-cross-origin`, and
`X-Frame-Options: DENY`. Content Security Policy is intentionally omitted for
now; enabling it requires a separate compatibility decision for Blazor
Interactive Server and Fluent UI.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Local topology | Aspire starts identity plus two instances of the web project. **[inferred]** | Run each service independently or share one profile. | Directly configured in `DigitalFortress.AppHost/AppHost.cs`. |
| Service defaults | Shared telemetry/discovery/resilience/health extension is used by the app. **[inferred]** | Duplicate service setup in each project. | Centralized in `DigitalFortress.ServiceDefaults/Extensions.cs`. |
| Target framework | .NET 11 with SDK 11.0.100 pinned. **[inferred]** | Older or unpinned SDK. | The project files and `global.json` specify the current target. |
| Data Protection key persistence | **Owner-approved direction (2026-11-30):** use a Kubernetes Secret-backed `IXmlRepository` when configured; preserve temporary-directory storage otherwise. **Owner-approved chart behavior:** enable it by default with a release-named Secret, retain the Secret on uninstall, allow opt-out or an externally managed Secret, narrowly scope access, require cluster encryption at rest, and fail explicitly rather than falling back when configured storage is unavailable. | Mounted Secret volume; chart opt-in only; keep only temporary storage. | The chart should persist keys across pod restarts and support multiple replicas, while local and non-chart deployments retain current behavior. |
| Unconfigured Data Protection keys | **Owner-approved (2026-12-08):** retain the temporary-directory fallback outside Development when no persistent repository is configured. | Fail application startup unless persistent storage is configured. | Preserve existing behavior and allow explicit chart opt-out. |
| Production health endpoints | **Owner-approved (2026-12-08):** expose anonymous `/health` readiness and `/alive` liveness endpoints in every environment; return status only, without individual check details. | Keep endpoints Development-only and use TCP probes. | The chart can use HTTP probes for readiness and process liveness without disclosing diagnostic details. |
| Kubernetes Data Protection API timeout | **Proposed:** bound each Secret read or write to 30 seconds, log failures, and propagate timeout/API errors to Data Protection. | Leave API requests unbounded or silently use local storage after failure. | Bound synchronous repository calls while preserving explicit failure for configured shared storage. |
| Baseline response headers | **Proposed:** configurable `nosniff`, `strict-origin-when-cross-origin`, and `DENY` values for the standard content-type, referrer, and framing headers; do not enable CSP in this change. | No security-header defaults; or enable CSP now. | Add browser hardening while avoiding a CSP that could break the interactive app before its policy is validated. |

## Open Questions & Future Decisions

### Deferred

1. Resolved 2026-11-30: support shared key persistence through a Kubernetes
   Secret-backed `IXmlRepository`; the Helm chart enables it by default using a
   retained release-named Secret, while other deployments remain opt-in.
2. Resolved 2026-12-08: production exposes anonymous status-only `/health`
   readiness and `/alive` liveness endpoints for Kubernetes probes.
3. The root `AGENTS.md` says .NET 10 while `global.json` and project files say
   .NET 11; update the instructions after confirming the intended target.
4. The launch profiles and two Aspire resources share OIDC configuration; no
   distinct server policy between `media` and `admin` is evident.

## References

- HLD: `docs/high-level-design.md` — System Design
- EARS: `docs/intent/runtime-services/runtime-services-specs.md`
- Application composition: `DigitalFortress.Web/Program.cs`,
  `DigitalFortress.Web/DigitalFortress.Web.csproj`
- Aspire: `DigitalFortress.AppHost/AppHost.cs`,
  `DigitalFortress.AppHost/DigitalFortress.AppHost.csproj`,
  `DigitalFortress.AppHost/AutheliaResource.cs`, `DigitalFortress.AppHost/Authelia/`,
  `DigitalFortress.AppHost/appsettings.json`,
  `DigitalFortress.AppHost/appsettings.Development.json`,
  `DigitalFortress.AppHost/Properties/launchSettings.json`,
  `aspire.config.json`
- Shared defaults: `DigitalFortress.ServiceDefaults/Extensions.cs`,
  `DigitalFortress.ServiceDefaults/DigitalFortress.ServiceDefaults.csproj`
- Global build configuration: `global.json`, `DigitalFortress.slnx`,
  `Directory.Build.props`, `Directory.Build.targets`
- Development environment: `.devcontainer/`
