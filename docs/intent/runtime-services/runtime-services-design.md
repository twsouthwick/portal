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
HTTP resilience, and health checks. Health and alive endpoints are mapped
only in Development. Application data-protection keys are stored under the
temporary directory by default. The Helm chart opts into a key-ring repository
by default, storing key XML in a namespaced Kubernetes Secret through the
Kubernetes API. The application retains temporary-directory storage when no
Secret is configured, including deployments outside the chart.

By default, the chart creates an empty Secret with a stable release-derived
name, configures the application to use it, and grants access only to that
Secret. The Secret is retained on Helm uninstall so the key ring survives
release removal; the chart skips rendering it when it already exists, allowing
safe reinstall. Operators may opt out or point the chart at an externally
managed Secret instead. The operator must enable Kubernetes encryption at rest.
Once configured, storage errors must remain visible and must not fall back to
instance-local temporary storage. All replicas retain the same Data Protection
application name and read the shared key ring.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Local topology | Aspire starts identity plus two instances of the web project. **[inferred]** | Run each service independently or share one profile. | Directly configured in `DigitalFortress.AppHost/AppHost.cs`. |
| Service defaults | Shared telemetry/discovery/resilience/health extension is used by the app. **[inferred]** | Duplicate service setup in each project. | Centralized in `DigitalFortress.ServiceDefaults/Extensions.cs`. |
| Target framework | .NET 11 with SDK 11.0.100 pinned. **[inferred]** | Older or unpinned SDK. | The project files and `global.json` specify the current target. |
| Data Protection key persistence | **Owner-approved direction (2026-11-30):** use a Kubernetes Secret-backed `IXmlRepository` when configured; preserve temporary-directory storage otherwise. **Owner-approved chart behavior:** enable it by default with a release-named Secret, retain the Secret on uninstall, allow opt-out or an externally managed Secret, narrowly scope access, require cluster encryption at rest, and fail explicitly rather than falling back when configured storage is unavailable. | Mounted Secret volume; chart opt-in only; keep only temporary storage. | The chart should persist keys across pod restarts and support multiple replicas, while local and non-chart deployments retain current behavior. |

## Open Questions & Future Decisions

### Deferred

1. Resolved 2026-11-30: support shared key persistence through a Kubernetes
   Secret-backed `IXmlRepository`; the Helm chart enables it by default using a
   retained release-named Secret, while other deployments remain opt-in.
2. Should health endpoints be available in production, and what readiness
   semantics are required?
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
