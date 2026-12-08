# High-Level Design: Digital Fortress

## Problem

People need a single authenticated entry point to discover and open the web
services available to them. Administrators need to describe those services
without rebuilding the Digital Fortress, and deployments need both directory/ZIP and
Kubernetes-backed catalog sources. The repository also contains a native
desktop/mobile client that authenticates to the Digital Fortress and displays the
authorized site catalog.

This description is reconstructed from the repository's README, application
composition, providers, chart, and client. It records current behavior, not a
new product commitment.

## Approach

Digital Fortress is an authenticated Blazor Interactive Server application. It composes
site metadata from file-backed sources and Kubernetes `DigitalFortressSite` resources,
then renders role- and browser-aware site discovery and launch experiences.
Static content is served by authenticated endpoints. Aspire supplies a local
development topology; shared service defaults supply observability,
service-discovery, resilience, and health-check configuration. A Helm chart
packages the server for Kubernetes. GitHub Actions validates and publishes
server and native-client artifacts.

**Owner-approved catalog scope:** The web Kubernetes provider discovers
DigitalFortressSite resources across all namespaces. ConfigMap content stays in the
referencing resource's namespace; Helm supplies cluster-wide read permissions.

**Owner-approved pod-linked catalog (2026-11-30):** A DigitalFortressSite can
optionally select pods by labels in its own namespace. The Kubernetes provider
marks the site available only when at least one matching pod is Running, Ready,
and not terminating. Offline sites remain in the catalog and authorized content
stays accessible. Web and native clients show muted offline cards, disable
launches, and offer a Hide offline apps toggle, off initially,
in a theme-matched toolbar above the catalog.
The browser and native clients use the account profile direction below for
this preference; the native client's disconnected copy is read-only.
This replaces workload references and desired-replica checks; Helm supplies pod
list and watch permissions instead of workload reads.

The standalone Tauri client confirms an untrusted Digital Fortress origin, authenticates
through the system browser using a public OIDC client, and consumes the
authenticated `/api/manifest` endpoint. It caches the returned manifest
encrypted and displays its authorized sites. `DigitalFortress.Web` remains the source
of the catalog and enforces authorization; the client does not read site files
or Kubernetes resources directly.

**Native catalog launch direction (issue #137):** Selecting an available
native catalog card launches its platform-matched app or installation
destination, with an app chooser when several match. Sites without a matching
app open in the isolated embedded browser for HTTPS, or the system browser
for HTTP. Details and usage guidance remain separately accessible. The native
client continues to use the authorized manifest and retains the existing
offline and embedded-browser security boundaries.

**Native website tabs (owner-approved; issue #209):** Android, Windows, and
Linux clients retain multiple embedded websites in a trusted tabbed viewer.
Users can switch tabs from the viewer or catalog, close one tab, or immediately
close all tabs. Returning to the catalog does not close tabs. Restart restores
an encrypted account/instance-scoped list of site identities at their currently
validated entry URLs, not visited pages or navigation histories. The Native
Client LLD defines tab lifecycle and the unchanged embedded security boundary.

**Owner-approved native tab presentation (issue #213):** Replace persistent tab
strips with a compact grid-icon tab switcher in the catalog and trusted viewer on
Android, Windows, and Linux. The button opens an in-app overview for selecting
and closing retained tabs. Catalog and website browsing share the original
application window/task, without moving remote content into the trusted
catalog WebView. External navigation and popup policies remain unchanged.

**Live Kubernetes catalog (owner-approved design, 2026-11-30; implemented)**

The owner selected a .NET `BackgroundService` that watches Kubernetes
resources, retains an in-memory snapshot, and exposes changes through
`IChangeToken`. The agreed scope includes site resources, referenced
ConfigMaps and selected pods, live updates for web and native clients, and
fail-closed behavior when Kubernetes synchronization fails.

The approved design replaces request-time Kubernetes reads with complete,
atomically published snapshots. Change tokens propagate through the provider
composition to Blazor and an authenticated native-client notification stream.
The existing manifest remains the native client's role-filtered data contract.
The Site Catalog, Digital Fortress Experience, Identity and Access, Native
Client, and Kubernetes Deployment LLDs contain the approved details. Ordinary
native network outages retain the existing visibly offline cache; confirmed
server synchronization failures invalidate it.

**[owner-approved; issue #53]** The client manifest can carry digital fortress-level
home-network CIDR ranges. The native client uses them to decide whether to
show internal sites; an address match is a presentation hint, not proof of
network identity or authorization. The site-catalog and native-client designs
define configuration, defaults, validation, and client behavior. Real-provider
and native-platform validation remain incomplete.

**[owner-approved; issues #112, #113, #116]** Roles are the only access
boundary. `IsPrivate` and `IsInternal` are presentation flags: the web UI hides
private sites outside private browsing and disables internal sites for remote
connections, while the manifest and static-content endpoints authorize by roles
alone. When file and Kubernetes sources both define a site ID, the file entry
wins; file manifests load at startup and change only on restart, while
Kubernetes resources update through live watches.

The owner has selected **Digital Fortress** as the name displayed in native
client onboarding. This presentation name does not introduce a separate
runtime or change the existing Digital Fortress service interfaces.

The owner-approved release policy separates development builds from stable versions:
pushes to `main` publish versioned native prereleases and a mutable `dev`
container image, while stable releases are created from `vMAJOR.MINOR.PATCH`
tags using the corresponding MinVer version. The stable container channel owns
`latest` and floating major/minor tags.

**Implemented client API boundary:** issue #6 defined the client manifest DTO
and schema metadata; issue #7 added the role-filtered `/api/manifest` endpoint
with ETag support. The native client requests that endpoint with a bearer
access token and does not access provider implementations directly. ASP.NET
Core's built-in OpenAPI support is enabled in development without a Swagger or
Scalar UI.

### Proposed server-backed user customization (issue #93)

This proposal describes new behavior for issue #93, not current
implementation. It adds an account-private profile alongside, not inside, the
administrator-managed site catalog. The versioned representation has a
`schemaVersion`, a server-controlled immutable `instanceId`, sparse `settings`,
and an ID-keyed `sites` map. Version 1 starts with the default-off
`hideOfflineApps` preference and personal sites
with a required name and absolute HTTP(S) URL, plus optional description,
Bootstrap icon, and categories. A missing preference remains distinct from an
explicitly saved `false`. Initial bounds are 100 sites, 256 KiB for the serialized
UTF-8 profile, a 120-character name, a 2048-byte URL, a 2000-byte description,
a 64-character icon, and up to 20 categories of 64 bytes each. URLs are
trimmed at the edges, require an absolute HTTP(S) form without user information,
and are validated without fetching or rewriting them. Names are trimmed and
must remain nonempty. Descriptions are trimmed. Icons must be Bootstrap icon
classes using only `bi` and a `bi-[a-z0-9-]+` token. Categories are trimmed,
nonempty, and deduplicated case-insensitively within one site while preserving
the first spelling and order. Across sites, only exact case-sensitive category
matches share a display group, matching current clients. Repeated URLs are
allowed and remain separate entries.

The server issues opaque UUID site IDs when a site is created; the combined
catalog distinguishes a personal site from a managed site by source and ID,
not by URL or ID alone. The web and native clients retain their existing
category ordering (alphabetical in the web client and first-seen in the native
client), including their existing `Other` category for uncategorized sites.
Personal sites do not acquire managed-site roles, content, app protocols, or
authorization to protected content. Native HTTPS sites may open in the
embedded browser; HTTP sites open in the system browser.

The profile service is backend-independent and separate from authentication,
HTTP transport, and the managed-catalog provider. Its initial durable provider
stores one namespaced Kubernetes custom resource per account, addressed by a
server-controlled stable opaque instance ID plus the validated OIDC issuer and
subject. The instance ID is operator-configured and remains stable across
restarts and hostname changes. The service never joins accounts by email or
display name. Kubernetes resource names are opaque derived identifiers; the
custom resource is accessed through the Kubernetes API, not directly through
etcd. The chart-managed CRD follows the retained-CRD and externally managed
CRD pattern from #128. Operators must configure and verify Kubernetes
encryption at rest for this custom resource; application-managed encryption
keys are not introduced. Profile RBAC is namespaced and separate from
managed-catalog permissions.

The authenticated profile API returns a strong ETag and requires `If-Match`
for every write. `GET /api/profile` returns the complete effective profile;
`PATCH /api/profile` applies an edit; `POST /api/profile/sites` creates one
personal site and returns its server-issued ID;
`POST /api/profile/migrations/hide-offline-apps` performs the one-time legacy
preference migration; and conditional `DELETE /api/profile` resets
user-editable fields without deleting the generation-bearing record. Profile
edits use JSON Merge Patch:

- Omitted members remain unchanged; `null` removes a member; arrays are
  replaced as a whole.
- Unknown and server-owned fields are rejected, including when set to `null`;
  the complete resulting profile is validated before persistence.
- An update preserves fields introduced by a newer compatible schema or fails
  explicitly if it cannot safely do so; it never silently drops unknown data.
- A missing precondition returns `428`; a stale precondition returns `412`.
  The provider compares versions atomically so concurrent updates and
  simultaneous first creation cannot silently overwrite one another. An
  identical migration retry replays its recorded outcome before a stale
  precondition is rejected.
- Site creation uses a conditional `POST` so the server can issue its UUID;
  edits and removals use existing IDs in the ID-keyed profile. Reset requires
  a current validator, clears user-editable fields, and preserves a new
  generation and migration protection, with explicit user confirmation in
  the client, so old validators cannot become valid again and a legacy value
  is not re-imported.

The existing local `hideOfflineApps` value is automatically imported only
when the account has no explicit server value or intentional reset. Import is
a one-time, server-atomic operation: an explicit server value or reset always
wins, competing clients cannot overwrite it, and the old local value is
retained until import is confirmed or safely skipped. The migration is
attempted at most once per local store; a completed import or safe skip is
not repeated after an account or instance switch. The legacy key is not
account-scoped, so the first import
can reflect a different person who used that browser or app. Most Used counts
are separate: they are stored per account and start fresh; counts left in a
browser by the earlier local tracker are not imported, because they may include
another person's launches. A persisted
client-generated migration ID makes retries safe after uncertain responses;
reset preserves existing outcomes and prevents later imports.

Profile loading and failure are independent of managed-catalog loading. A
valid personal profile remains usable when the managed catalog explicitly
reports unavailable; managed sites and their protected content continue to
fail closed. If profile storage is unconfigured or unavailable, sign-in and
the managed catalog remain usable, customization is visibly unavailable, and
the profile API returns an explicit `503`; no local or ephemeral write may be
reported as saved. The native client may display its last successfully saved
profile from an encrypted account-scoped cache while disconnected, but edits
require a connection. Blazor calls the shared profile service in process under
its authenticated principal; native HTTP calls use the existing validated
bearer-token boundary. Both resolve the same server-side identity and enforce
the same profile validation and concurrency rules. Profile notifications are
generic account-scoped invalidations, separate from the managed-catalog change
stream. The approved #129 delivery uses a bearer-authenticated SSE stream for
native clients and the same account-scoped in-process subscription for Blazor
circuits, without a new SignalR hub. A namespaced Kubernetes profile watch
notifies all connected server instances; clients re-read the profile and use
its existing conditional-write validators rather than receiving profile data
in events. Watch failure and recovery are independent of catalog availability.
For an open browser circuit, the subscription is established before profile
reads and drives renderer-dispatched refreshes of both personal sites and the
shared preference. Unsaved edits retain their original conditional validator
until a conflict is reported and the user explicitly retries.

The affected component designs keep the boundaries separate: Identity and
Access owns validated account scope and endpoint authentication; Site Catalog
owns the versioned profile contract, personal-site validation, and provider
boundary; Digital Fortress Experience owns browser presentation and legacy
preference migration; Native Client owns its presentation and encrypted
account-scoped cache; Kubernetes Deployment owns the profile CRD, RBAC, and
operator lifecycle.

The provider supports concurrent writers, but this does not establish
multi-replica web readiness: the current web deployment stores cookie
data-protection keys under `/tmp`, and `docs/deployment.md` requires one
replica.

**[owner-approved design; issue #16]** Manual native-client onboarding first
checks for an optional externally supplied, non-sensitive well-known
discovery document. DNS-SD/mDNS LAN discovery is separate work (issues #14
and #70).

## Target Users

**Owner-approved UI direction (2026-11-28):** Native apps and the web Digital Fortress
start catalog browsing with categories, then show only the selected category's
sites. Version footers remain visible outside scrolling content on every
screen, with mobile safe-area spacing. Existing authorization and launch
behavior are unchanged. The digital-fortress-experience and native-client LLDs own the
navigation and layout details.

**Owner-selected theme direction (2026-11-30):** The native client aligns its
surfaces and controls with the web Digital Fortress's Fluent styling while
retaining system light/dark selection and colored categories. It uses the
shared concentric-walls mark introduced on main.
The native-client LLD owns the presentation details.

- **Digital Fortress users** need to find and open the sites available to their identity,
  browser, and device.
- **Digital Fortress operators** configure OIDC, site manifests or Kubernetes resources,
  and deployment settings.
- **Digital Fortress developers** run the local Aspire topology and verify server and
  native-client changes across the supported CI targets.

These user roles are inferred from the implemented interfaces and setup
documentation.

## Goals

- Require authentication for the Digital Fortress and its protected content endpoints.
- Present a catalog whose site details can be supplied without changing
  application code.
- Apply role checks to site visibility and static-content requests.
- Support local development through the documented Aspire topology.
- Build, test, package, and publish the server and native shell through the
  repository's documented automation.

These goals summarize existing behavior; they have not been independently
approved as future product requirements.

## Non-Goals

- The native client does not reimplement the Digital Fortress catalog or access its
  file-backed or Kubernetes-backed sources directly.
- A home-network CIDR match does not establish trust or authorize access.
- The Digital Fortress name does not establish a separate deployment or
  runtime.
- The mapping does not assert that every current implementation detail is an
  intended invariant. Unexplained or inconsistent behavior is recorded as an
  open question in the relevant design.

## Tenets

The following are inferred from current implementation and documentation and
remain subject to owner confirmation:

- **Keep site metadata external to application code.** File manifests and
  Kubernetes resources provide catalog entries.
- **Enforce identity at server boundaries.** UI filtering is complemented by
  authorization on protected endpoints.
- **Make local and deployed operation use the same Digital Fortress application.**
  Aspire and Helm configure the same web project for different environments.

## System Design

```mermaid
flowchart LR
  User[Authenticated user] --> Web[DigitalFortress.Web]
  Web --> Auth[OIDC identity provider]
  Web --> Catalog[Composite site catalog]
  Catalog --> Files[Directory or ZIP manifests]
  Catalog --> K8s[DigitalFortressSite resources and ConfigMaps]
  Web --> Profiles[User-profile service and API]
  Profiles --> ProfileCRD[Namespaced user-profile CRD]
  Web --> Browser[Blazor UI and browser interop]
  Web --> Content[Authorized static-content endpoint]
  Aspire[DigitalFortress.AppHost] --> Web
  Aspire --> Authelia[Development Authelia]
  Defaults[DigitalFortress.ServiceDefaults] --> Web
  Chart[Helm chart and CRD] --> Web
  User --> Client[DigitalFortress.Client Tauri shell]
  Client -->|System-browser OIDC / PKCE| Auth
  Client -->|Bearer GET /api/manifest| Web
  Client -->|Bearer profile API| Web
  CI[GitHub Actions] --> Web
  CI --> Client
```

The catalog path describes current repository wiring. The native client uses
the authenticated profile API for its account preference, and the server
accesses a separate namespaced custom resource rather than mixing personal
data into the managed catalog. Native personal-site presentation is separate work.

The mapped leaf designs are:

1. Identity and access — `docs/intent/identity-and-access/`
2. Site catalog and content sources — `docs/intent/site-catalog/`
3. Digital Fortress experience — `docs/intent/digital-fortress-experience/`
4. Native client shell — `docs/intent/native-client/`
5. Local runtime and service defaults — `docs/intent/runtime-services/`
6. Kubernetes deployment — `docs/intent/kubernetes-deployment/`
7. Build and delivery — `docs/intent/build-delivery/`

This seven-segment, behavior-oriented breakdown is an agent-selected medium
slicing, authorized by the owner with the instruction to use best choices and
document assumptions. It is not a claim that the owner has reviewed each
boundary.

## Key Design Decisions

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Catalog composition | File provider precedes Kubernetes provider; first matching site ID wins. **[inferred]** | Kubernetes overrides files; merge duplicate sites; reject duplicates across sources. | This is directly observable in provider registration and composition (`DigitalFortress.Web/Program.cs:89`, `DigitalFortress.Web/Services/CompositeDigitalFortressProvider.cs:10-45`). The desired override policy is unconfirmed. |
| Identity integration | OIDC authorization code flow with PKCE and `groups` as role claims. **[inferred]** | Anonymous Digital Fortress; different identity protocol or claim mapping. | Application configuration and local Authelia configuration establish this behavior (`DigitalFortress.Web/Program.cs`, `DigitalFortress.AppHost/Authelia/configuration.yml`). |
| Client boundary | A standalone Tauri client authenticates as a public OIDC client and consumes the authorized `/api/manifest`; `DigitalFortress.Web` remains the catalog and authorization source. | Reimplement the catalog or read provider data directly in the client. | Keeps the native UI separate while preserving server-side authorization. |
| Deployment packaging | Helm deploys the existing web container and its Kubernetes permissions. **[inferred]** | External deployment-only configuration or a separate operator. | The chart defines the deployment, service, service account, RBAC, and CRD. The operational boundaries beyond this chart are not established. |
| Release channels | **Owner-approved design:** main publishes a native prerelease for each MinVer version and a rolling `dev` container image; stable `vMAJOR.MINOR.PATCH` tags publish stable releases. Stable container tags also advance `latest`, `MAJOR.MINOR`, and `MAJOR`. | Publish every main build as `latest`; update one rolling native prerelease. | Keep deployments pinned to a chart/image version and make each development release independently discoverable. Detailed behavior is in `docs/intent/build-delivery/build-delivery-design.md`. |

## Success Metrics

The repository does not define product-level success metrics. Observable
verification signals are:

- Server tests pass and `dotnet build DigitalFortress.slnx` succeeds.
- Digital Fortress frontend typecheck and production bundle build succeed as part of the
  web project build.
- Helm lint and container packaging validation succeed in CI.
- Client CI builds and smoke-tests the configured desktop and Android targets.

These are engineering checks, not measures of Digital Fortress adoption or user
satisfaction.

## Open Questions

- Are the development-only Authelia credentials and client secret isolated
  from all non-development deployments?
- Should production deployments use persistent/shared data-protection keys,
  probes, resource limits, or more than one replica?
- Can the native client be validated against the real OIDC provider and
  platform credential stores on supported targets? See
  `docs/arrows/native-client.md`.
- For #93, what reset confirmation should clients use, and how should personal
- The existing `AGENTS.md` states .NET 10 and says there are no test projects;
  project files instead target .NET 11 and include `DigitalFortress.Web.Tests`. The
  repository's instructions and actual project state disagree.

## References

- Repository overview and operational documentation: `README.md`
- Application composition: `DigitalFortress.Web/Program.cs`
- Local topology: `DigitalFortress.AppHost/AppHost.cs`
- Shared runtime defaults: `DigitalFortress.ServiceDefaults/Extensions.cs`
- Kubernetes deployment: `chart/`
- Native-client state: `DigitalFortress.Client/`
- LID navigation: `docs/arrows/index.yaml`; work tracking: GitHub Issues
