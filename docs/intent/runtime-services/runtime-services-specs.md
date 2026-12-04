# Local Runtime and Service Defaults Specifications

These brownfield EARS specifications record behavior observed in the current
implementation. `[x]` means the behavior exists; it does not mean a test
currently cites the ID. Traceability is partial.

- [x] **RUNTIME-001** When the Aspire AppHost runs, it shall start the development Authelia resource with the checked-in configuration, mounted TLS certificate and signing key, secret parameters, and an HTTPS health check. Evidence: `DigitalFortress.AppHost/AutheliaResource.cs`, `DigitalFortress.AppHost/Authelia/`; the topology was checked manually, not by an automated AppHost test.
- [x] **RUNTIME-002** When the Aspire topology starts the Digital Fortress, it shall launch the `media` and `admin` web resources with the same OIDC issuer and client settings and wait for Authelia to become healthy. Evidence: `DigitalFortress.AppHost/AppHost.cs`; the topology was checked manually, not by an automated AppHost test.
- [x] **RUNTIME-003** When the web application registers service defaults, it shall configure OpenTelemetry, service discovery, HTTP resilience, and health checks. Evidence: `DigitalFortress.ServiceDefaults/Extensions.cs:20-47,74-129`.
- [x] **RUNTIME-004** When the application runs in Development, it shall map the configured health and alive endpoints. Evidence: `DigitalFortress.ServiceDefaults/Extensions.cs:109-129`.
- [x] **RUNTIME-005** When the web project is built, it shall target .NET 11 using the SDK version pinned in `global.json`. Evidence: `global.json:1-5`, `DigitalFortress.Web/DigitalFortress.Web.csproj:1-45`.
- [x] **RUNTIME-006** When no Kubernetes Data Protection Secret is configured, the application shall persist data-protection keys beneath the process temporary-directory path. Evidence: `DigitalFortress.Web/Program.cs:181-184`.
- [x] **RUNTIME-007** When a Data Protection Secret is configured, the application shall use an `IXmlRepository` to read and write shared key XML in that Secret in the application's namespace. If the configured Secret cannot be read or written, the application shall surface the storage failure and shall not fall back to temporary-directory storage. Evidence: `DigitalFortress.Kubernetes/KubernetesDataProtectionXmlRepository.cs`; tests: `DigitalFortress.Kubernetes.Tests/KubernetesDataProtectionXmlRepositoryTests.cs`.
- [x] **RUNTIME-008** When concurrent instances write Data Protection keys to the shared Secret, the repository shall use Kubernetes resource-version conflict handling that preserves keys written by other instances and shall report failure after exhausting retries. Evidence: `DigitalFortress.Kubernetes/KubernetesDataProtectionXmlRepository.cs`; tests: `DigitalFortress.Kubernetes.Tests/KubernetesDataProtectionXmlRepositoryTests.cs`.
