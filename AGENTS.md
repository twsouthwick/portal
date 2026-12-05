# Agent Guide

## Start Here

- Read [README.md](README.md) for product behavior, site manifests, and deployment.
- Read [developer.md](developer.md) for local setup, project boundaries, build, tests, and CI.
- Use the pinned SDK from `global.json` (currently .NET 11.0.100); CI uses Node.js 24.
- Run commands from the repository root unless a command specifies another directory.

## Build and Run

- Build and validate the full solution with `dotnet build DigitalFortress.slnx`.
- Run the Aspire development topology with `aspire run`; `DigitalFortress.AppHost/AppHost.cs` starts the `media` and `admin` web profiles.
- For frontend-only work, use `cd DigitalFortress.Web && npm run dev`. Use `npm run build` for a production bundle, `npm run watch` while iterating, and `npm run clean` to remove generated output.
- `DigitalFortress.Web/DigitalFortress.Web.csproj` runs a frontend build before every .NET build and installs npm dependencies when `node_modules` is absent. Debug uses `npm run dev`; other configurations use `npm run build`.
- Run `dotnet test DigitalFortress.slnx` when changes affect tested behavior; validate frontend changes with the relevant npm build.
- Run one test with `dotnet test DigitalFortress.Web.Tests/DigitalFortress.Web.Tests.csproj --filter 'FullyQualifiedName=DigitalFortress.Web.Tests.CompositeDigitalFortressProviderTests.GetSiteDetails_CombinesProvidersAndPrefersFirstForDuplicateIds'`.
- Lint the Helm chart with `helm lint ./chart --set oidc.authority=https://identity.example.com --set oidc.existingSecret=digital-fortress-oidc`.
- Native client tests have platform-specific prerequisites; see `developer.md`. On Linux, after building the client and installing the required WebDriver tools, run `cd DigitalFortress.Client && xvfb-run -a npm run test:e2e`.

## Project Boundaries

- `DigitalFortress.AppHost` is the Aspire orchestrator and owns local resource/profile wiring.
- `DigitalFortress.ServiceDefaults` owns shared Aspire defaults such as telemetry, health checks, service discovery, and HTTP resilience.
- `DigitalFortress.Web` is the Blazor Interactive Server application. `Program.cs` is its composition root.
- `DigitalFortress.Core` owns the site provider abstractions and catalog model (`IDigitalFortressProvider`, `SiteInfo`, `DigitalFortressDetails`, `ISiteStatusProvider`, `DigitalFortressProviderBuilder`).
- `DigitalFortress.Kubernetes` owns the Kubernetes integration: the `DigitalFortressSite` catalog provider, pod-backed site status, and Secret-backed Data Protection keys. Its tests live in `DigitalFortress.Kubernetes.Tests`.
- `DigitalFortress.Web/Services` owns Digital Fortress/site loading, Markdown conversion, and click tracking. Providers combine an optional `SITE_PATH` directory or ZIP with Kubernetes `DigitalFortressSite` resources; file entries win duplicate IDs. Bundled sites are the fallback when no provider is configured. File manifests load at startup, while Kubernetes resources are read on subsequent Digital Fortress loads.
- `DigitalFortress.Web/Browser` owns browser and JavaScript interop. Razor components should use `IClientBrowserSession` instead of invoking the bundled JavaScript directly.
- `DigitalFortress.Web/ts` and `DigitalFortress.Web/css` are frontend sources. Vite emits the ES module, CSS, and fonts into generated, gitignored `DigitalFortress.Web/wwwroot/dist`; do not edit or commit that output. Both frontends use Vite and strict TypeScript checking.
- `DigitalFortress.Client` is a standalone Tauri shell with shared UI tests and platform-specific adapters; it can check and save a manually entered Digital Fortress URL (`src-tauri/onboarding`), sign in with OIDC, and show an encrypted-cached site list (`src-tauri/session`).

## Conventions and Pitfalls

- Follow existing Razor component and colocated `.razor.css` patterns; use the configured Fluent UI components and Bootstrap Icons rather than introducing another UI system.
- Shared project settings (target framework, nullable, implicit usings, `runtime-async`, and `*.Tests` test packages) live in `Directory.Build.props` and `Directory.Build.targets`; do not repeat them in individual project files.
- Keep nullable reference types enabled and preserve async APIs across service and browser-interop boundaries.
- Treat implementation and configuration as authoritative when documentation differs. Current frontend sources are under `DigitalFortress.Web/ts` and `DigitalFortress.Web/css`.
- OIDC configuration uses the `Oidc` section. The `groups` claim supplies Digital Fortress roles, and Aspire configures local Authelia from `DigitalFortress.AppHost/Authelia`.
- Site visibility and static-content authorization are both role-sensitive; when changing manifest or provider behavior, verify both the rendered site list and mapped content endpoints.
- Keep changes scoped to the owning project and do not edit generated `artifacts`, `obj`, `node_modules`, or `wwwroot/dist` content.

## Commits and Pull Requests

- Use Conventional Commits for commit subjects and PR titles (for example, `feat: ...` or `fix: ...`). Identify breaking changes with `!` and describe them in a `BREAKING CHANGE:` footer.
- Start PR descriptions directly with the user or operator scenario the change enables: who benefits, what they can now do, and how behavior differs from before. Do not add a scenario heading, implementation lists, or validation logs to the description.
- When useful, post a follow-up PR comment covering what changed, review focus areas, migration or compatibility notes, and validation performed or still pending.
- Do not include Agent assessment blocks in PR descriptions.

## LID
- Mode: Full
- Version: 1.4.7

## Linked-Intent Development (MANDATORY)

Use the project skill `linked-intent-dev` for code changes and `arrow-maintenance` to navigate or audit maps when available; ask for either by name if it is not selected automatically. Otherwise follow [`docs/lid/workflow.md`](docs/lid/workflow.md). Intent flows downstream:

```
HLD → LLDs → EARS → Tests → Code
```

Treat design documents as the source of truth. Inspect and approve each phase before continuing; do not make a judgment call for the owner when a decision or interpretation is ambiguous. For brownfield mapping, read every in-scope source and configuration file, present distinct segmentation lenses and granularity options, and obtain approval of the final component boundaries before creating maps. Do not claim coverage for files that were not inspected.

Track work in GitHub Issues, not in repository documents: Epic → Feature → User Story/Task via native sub-issues, Bug for defects, "blocked by" links for dependencies, and the [project board](https://github.com/users/twsouthwick/projects/1) for status. When you start work on an issue, run `node .github/scripts/issue-status.mjs <N> "In Progress"`; set it back to `Todo` if you stop without finishing. Put acceptance criteria in the issue (EARS wording and spec IDs when normative) and link the issue from the pull request. Never add status, next steps, drift, verification gaps, coverage counts, or audit dates to `docs/arrows/` or `docs/intent/`; file or update an issue instead.

Use `docs/arrows/index.yaml` to find the owning segment, then follow its arrow document to the design, EARS specifications, tests, and implementation. Update arrow documents only when references, spec ranges, or segments change. Code and tests should cite applicable EARS IDs with `@spec` annotations.

Copilot does not run LID's Claude Code `/map-codebase` command. Follow the documented manual phase gates instead; do not imply that the plugin command or its automatic stops are available in Copilot.
