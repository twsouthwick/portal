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
temporary directory in the current implementation.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Local topology | Aspire starts identity plus two instances of the web project. **[inferred]** | Run each service independently or share one profile. | Directly configured in `DigitalFortress.AppHost/AppHost.cs`. |
| Service defaults | Shared telemetry/discovery/resilience/health extension is used by the app. **[inferred]** | Duplicate service setup in each project. | Centralized in `DigitalFortress.ServiceDefaults/Extensions.cs`. |
| Target framework | .NET 11 with SDK 11.0.100 pinned. **[inferred]** | Older or unpinned SDK. | The project files and `global.json` specify the current target. |

## Open Questions & Future Decisions

### Deferred

1. Should data-protection keys persist across restarts or be shared across
   replicas?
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
