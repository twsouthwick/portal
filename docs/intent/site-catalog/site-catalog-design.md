---
parent: high-level-design
prefix: SITE
---
# Site Catalog

## Context and Design Philosophy

The catalog turns site definitions from local files, ZIP archives, and
Kubernetes custom resources into a common `DigitalFortressDetails`/`SiteInfo` model.
Provider contracts are asynchronous; the composite uses registration order
for deterministic precedence. The same catalog provides metadata to the UI
and content providers to the static-content endpoint.

## Sources and Composition

The file provider reads the Digital Fortress manifest and child site manifests from the
configured directory or ZIP. It attaches optional `usage.md` and `content/`
resources. If `SITE_PATH` is absent, the bundled `DigitalFortress.Web/sites` directory
is used.

The Kubernetes provider reads namespaced `DigitalFortressSite` resources from
`digitalfortress.swick.app/v1alpha1`. It is enabled when in-cluster configuration or a
kubeconfig is available. The owner-approved scope is all namespaces, using the
cluster-wide list endpoint for both catalog loading and individual site lookup.
`DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` is no longer used. It maps resource metadata into
`SiteInfo` and loads referenced ConfigMaps in the DigitalFortressSite's own
`metadata.namespace`; missing namespace metadata for a content reference is an
explicit error, not a fallback to the release or default namespace. A content
key may restrict which ConfigMap entry is exposed. Site IDs must be unique
across namespaces, with case-insensitive duplicates remaining errors.

`CompositeDigitalFortressProvider` uses the first provider's Digital Fortress details and the
first site for a case-insensitive duplicate ID. `Program.cs` registers file
before Kubernetes, so a file entry wins a duplicate. Provider errors are not
silently treated as empty results.

## Workload-linked Sites (Owner-approved)

The owner selected an optional `spec.workloadRef` with `kind` and `name`.
Supported kinds are exactly `Deployment`, `StatefulSet`, and `ReplicaSet`
from `apps/v1`. The reference resolves only in the DigitalFortressSite's
`metadata.namespace`; there is no cross-namespace reference field.

On each catalog load or individual lookup, the provider reads the named
workload and checks `spec.replicas > 0`, not observed or ready replicas.
An omitted replica count uses the Kubernetes default of one. Sites without a
reference retain their existing behavior and cause no workload reads.
Zero replicas or a workload GET returning 404 make the site unavailable:
catalog loading omits it and individual lookup returns null. This also makes
its static-content endpoint return 404, while the shared catalog ensures the
Blazor UI and client manifest omit it without introducing availability fields.
Availability is evaluated before fetching ConfigMap content.

Invalid references, unsupported kinds, missing namespace metadata, malformed
workload responses, and negative replica counts are explicit errors.
Only a 404 from the named workload read means unavailable; permission,
connectivity, and other API errors continue to propagate. A missing workload
is logged as a warning with the site and reference identity.
Duplicate DigitalFortressSite IDs remain errors even if one duplicate is unavailable.
Each request reads current state; no watch, cache, scaling action, or health
probe is introduced. Desired replicas express operator intent, not readiness.

The Kubernetes Deployment segment owns the matching optional CRD schema and
cluster-wide `get` permissions for these three workload kinds. The runtime
validates the reference as well, so older CRDs or direct provider inputs cannot
silently bypass validation.

### Status Abstraction (Owner-approved)

`ISiteStatusProvider<TSite>` exposes asynchronous
`GetSiteStatusAsync(TSite, CancellationToken)` returning a shared `SiteStatus`
enum (`Available`, `Unavailable`). The Kubernetes implementation accepts
`KubernetesDigitalFortressSiteResource` and owns reference validation, workload reads,
and missing-workload logging. Errors remain exceptions, not status values.
`KubernetesDigitalFortressProvider` accepts an injectable implementation, with a default
using the same Kubernetes client, and uses it before mapping content in both
catalog and individual lookup paths. No status field is added to `SiteInfo`,
no public status endpoint is introduced, and no other provider changes.

## Live Kubernetes Snapshots (owner-approved design, 2026-11-30)

**Confirmed direction:** the owner selected a `BackgroundService`, in-memory
snapshots, and `IChangeToken` propagation. Watches include DigitalFortressSites,
referenced ConfigMaps, and linked workloads. Both client experiences update
live, and synchronization failures fail closed. The owner approved the
architecture below, which is implemented and replaces the request-time
behavior above.

### Watch ownership and snapshot publication

A singleton hosted `BackgroundService` owns Kubernetes synchronization and
snapshot lifetime. The Kubernetes provider reads its state; the hosted service
and provider share one snapshot owner rather than creating a watcher per
request, Blazor circuit, or native connection. Kubernetes-disabled and file-only
deployments do not start a watcher.

An initial cluster-wide DigitalFortressSite list establishes resource versions.
Each watch resumes from its list or last processed resource version. Add,
modify, and delete events update an internal resource store keyed by Kubernetes
namespace/name and UID, not by site ID; this preserves duplicate-ID validation
and handles deletion followed by recreation. Expired resource versions trigger
a complete relist, including pagination where applicable. Normal finite watch
timeouts reconnect without declaring an otherwise synchronized snapshot failed.
Transport, authorization, decoding, and API errors are logged, mark the source
unavailable, and retry with bounded exponential backoff and jitter.

Referenced ConfigMaps and supported workloads have deduplicated, namespaced
list/watch subscriptions filtered by `metadata.name`. Adding or changing a
reference starts its subscription before publishing the dependent site;
removing the last reference retires it. Subscription generations prevent
retired watchers from publishing late events. Missing workloads retain their
existing unavailable-site meaning; missing required ConfigMap content remains
an error. Watches also observe later creation of an initially missing object.
Content subscriptions are required only for sites that pass status evaluation;
an unavailable workload omits its site without fetching ConfigMap content.

The service builds fully materialized, read-only snapshots containing site
metadata, workload-derived availability, and ConfigMap-backed content bytes.
The default workload evaluator uses synchronized workload data, while the
existing injectable `ISiteStatusProvider<TSite>` extension point is preserved
for background evaluation. No request path performs Kubernetes API reads.
Initial publication waits for all required dependency lists; later rebuilds
serialize/coalesce changes and publish one complete state, never a partial
catalog. Each request captures one published state for its operation.

### Change-token contract

`IDigitalFortressProvider.GetChangeToken()` supplies a renewable `IChangeToken`.
Unchanging providers return `NullChangeToken.Singleton`; the composite combines
its providers' tokens. Consumers use `ChangeToken.OnChange` and dispose their
subscriptions with their own lifetime, rather than adding a parallel CLR-event
notification mechanism.

Publication atomically replaces the snapshot/state and current token before
signaling the previous token, outside state locks. Subscribers therefore read
the new state in their callback and can register for the following change.
Changes to readiness, errors, or recovery also rotate the token, even when site
metadata is unchanged. Subscriber failures are logged without terminating the
watch service. Subscribing before the initial read avoids missed-update races.
Shutdown cancels watches, retires subscriptions, and disposes owned resources.

### Unavailable state and existing behavior

Before initial synchronization, after a synchronization/validation failure, or
while a full resynchronization is required, the Kubernetes provider exposes an
explicit unavailable state rather than a stale or empty successful catalog.
Manifest requests return the existing 503 problem response; Kubernetes-backed
content requests also return 503, not a misleading 404. Recovery publishes a
fresh complete snapshot and signals subscribers. An authoritative empty site
list remains a successful empty catalog.

File-source precedence, duplicate-ID rejection, namespace boundaries, role
filtering, desired-replica semantics, and file-source refresh behavior remain
unchanged. A failing Kubernetes source prevents a partial composite catalog;
an independently resolved file-backed content request keeps its existing
precedence. Web and native presentation behavior is specified in their LLDs.
Each server replica maintains its own watch state; no distributed cache or
cross-replica ordering is introduced.

## Content Endpoint

The catalog maps a site's `IFileProvider` to
`/{siteId}/content/{**path}`. The endpoint rejects empty and traversal-like
paths, requires a file, and supports range processing and MIME-type inference.
Authentication and role policy are defined by the Identity and Access segment.

## Client Manifest

The client manifest is a versioned, client-safe contract that native clients
consume. It is projected from the result of
`IDigitalFortressProvider.GetSiteDetailsAsync`, so file-, ZIP-, and Kubernetes-backed
sites reach clients through the same composite catalog as the Blazor UI.
Kubernetes `DigitalFortressSite` remains an input that `KubernetesDigitalFortressProvider` maps
into `SiteInfo`; it is not the client model. Clients never query providers or
Kubernetes directly.

### Shape

| Level | Field | Source |
|---|---|---|
| Manifest | `schemaVersion` | Constant; currently `1`. |
| Manifest | `name`, `description` | `DigitalFortressDetails.Name`, `Description` |
| Manifest | `homeNetworkCidrs` | Optional digital fortress-level IPv4 and IPv6 CIDR strings |
| Manifest | `sites` | Authorized `DigitalFortressDetails.Sites`, in provider order |
| Site | `id`, `name`, `description`, `icon`, `categories` | Same-named `SiteInfo` fields |
| Site | `url` | `SiteInfo.Url` after validation; omitted (null) when invalid or empty |
| Site | `usageInstructions` | `SiteInfo.UsageInstructions` as raw Markdown |
| Site | `isInternal`, `isPrivate` | Same-named `SiteInfo` flags |
| Site | `apps` | Valid `SiteInfo.Apps` entries |
| App | `name`, `scheme`, `storeId` | Same-named `SiteApp` fields |
| App | `store` | `SiteApp.Store` as a lowercase string, e.g. `google` |

`SiteInfo.Content`, `SiteInfo.Roles`, and provider or Kubernetes objects are
never part of the manifest. Roles remain server-side authorization input.

### Versioning

`schemaVersion` is an integer in the manifest body. Additive, optional fields
do not change it; clients ignore unknown fields. Removing or renaming a field,
or changing a field's type or meaning, increments it.

### Filtering

Only sites for which `SiteInfo.IsAuthorized(ClaimsPrincipal)` succeeds are
included, reusing the Identity and Access role rule (AUTH-003). The manifest
does not apply the web UI's private-browsing or remote-IP behavior (UX-003,
UX-004); it carries `isPrivate` and `isInternal` so the client can decide. It
also returns every valid app rather than filtering by device platform; the
client selects apps for its own OS. This keeps one representation per user,
which suits conditional requests. If no site is authorized, `sites` is empty.

### Home-network ranges (owner-approved; issue #53)

An operator may specify `homeNetworkCidrs` in the root sites `manifest.json`,
as an array of IPv4 or IPv6 CIDR strings. The file and ZIP providers attach
the list to `DigitalFortressDetails`; the composite keeps the first provider's digital fortress
metadata as it does for the digital fortress name. A Kubernetes-only deployment has no
configured list unless it also supplies a file source through `SITE_PATH`.

The projection omits the optional field when the source omits it, and
preserves an explicitly empty array. A client treats both cases as the
default ranges: `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, and
`fc00::/7`. Configured nonempty lists replace, rather than extend, the
defaults. The additive field keeps `schemaVersion` at 1; the response ETag
continues to cover the complete role-filtered representation.

Each entry must be an IPv4 or IPv6 address followed by `/` and a numeric
prefix length from 0 through 32 or 128, respectively. Host bits may be set;
matching uses the indicated network prefix. A null, non-array, non-string,
malformed address, missing prefix, or out-of-range prefix is an error rather
than an omitted entry or a default. A file-provider error is logged and the
client manifest endpoint returns its existing 503 problem response, not a
partial manifest.

The field is only a client presentation hint. It does not change role
filtering, static-content authorization, or the web digital fortress's separate
remote-IP behavior.

### URL and protocol validation

A site `url` is kept only when it is an absolute `http` or `https` URI;
otherwise it is omitted and the site is still returned. An app is kept only
when its `scheme` is an absolute URI whose scheme is not `javascript`, `data`,
`file`, or `vbscript`; otherwise that app is omitted. `storeId` is passed
through unchanged because it may be a URL or a bare store ID (UX-008). The
allowlist of supported launch schemes and plugin handoffs is a later decision
for the service plugin contract.

### Error responses

The endpoint returns RFC 9457 problem details: an unauthenticated request
receives 401, and a provider failure receives 503 rather than a partial
manifest. An authenticated user with no authorized sites receives a successful
manifest with an empty `sites` list.

### Publication

The `ClientManifest`, `ClientSite`, and `ClientSiteApp` records in
`DigitalFortress.Web/Services/ClientManifest.cs` are the contract's code form. Each type
and field carries a description, and `store` is a string enumeration of
`none`, `apple`, `macos`, `google`, `microsoft`, `windows`, and `linux`, so a
generated schema documents the contract. A client-specific store enumeration
keeps the wire values independent of the internal `AppStore` model.

The manifest endpoint publishes this schema through ASP.NET Core's built-in
OpenAPI document (`AddOpenApi`, `MapOpenApi`), declaring the manifest response
and its 401 and 503 problem-details responses, plus its JWT bearer security
scheme. The document is served only in the Development environment, for
client type generation; no Swagger or Scalar UI is served. The generated
document is the machine-readable form of this contract.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Common metadata shape | Map all providers to `SiteInfo`. **[inferred]** | Provider-specific UI models. | UI consumes one model (`DigitalFortress.Web/Services/SiteInfo.cs`). |
| Duplicate resolution | Registration order, first match wins. **[inferred]** | Merge or reject duplicate IDs. | Implemented by `CompositeDigitalFortressProvider`; files are registered first (`DigitalFortress.Web/Program.cs:89`). Desired precedence is unconfirmed. |
| File refresh | File manifest parsing is cached by the provider instance. **[inferred]** | Reload each request or watch for changes. | Current implementation caches its load task; README also directs operators to restart after file changes. |
| Kubernetes reads | Query resources through the Kubernetes API and fetch referenced content. **[inferred]** | Watch/cache or a separate synchronization process. | This is the current provider contract; latency, caching, and refresh expectations are not specified. |
| Kubernetes scope | **Owner-approved:** discover all namespaces; resolve ConfigMaps in the resource namespace and reject duplicate site IDs. | Namespace filtering; choose the first cross-namespace duplicate. | Sites anywhere in the cluster contribute to one catalog without arbitrary duplicate selection or cross-namespace content fallback. |
| Client manifest source | Project from `IDigitalFortressProvider.GetSiteDetailsAsync`. | Expose `DigitalFortressSite` or a separate client catalog. | Owner-approved (issue #6): one catalog for UI and clients. |
| Client manifest versioning | Integer `schemaVersion` body field. | URL-path versioning; both. | Owner-approved (issue #6). |
| Private/internal sites in the manifest | Include with `isPrivate`/`isInternal` flags. | Exclude, or include without flags. | Owner-approved (issue #6): the client applies context-dependent behavior. |
| Home-network configuration | **[owner-approved; issue #53]** Optional root sites manifest list; absent or empty uses client defaults. | Separate application setting; empty matches nothing. | Keeps digital fortress metadata with its existing file source while retaining compatibility with older manifests. |
| App platform filtering in the manifest | Return all valid apps. | Server filters by a client-supplied OS. | Owner-approved (issue #6): one cacheable representation per user. |
| Invalid URLs and schemes | Omit the invalid site URL or app; keep the site. | Reject the whole site; HTTPS-only. | Owner-approved (issue #6); the scheme allowlist is deferred to the plugin contract. |
| Manifest errors | RFC 9457 problem details; 401, 503, empty list. | Bare status codes. | Owner-approved (issue #6). |
| Client manifest publication | Built-in OpenAPI document, Development only, no UI; records carry descriptions and a string store enumeration. | Design table only; always-on or anonymous document; Swagger/Scalar UI. | Owner-approved (issue #6): enables client type generation without exposing a public API browser. |

## Open Questions & Future Decisions

### Deferred

1. Is file-over-Kubernetes precedence a required product rule?
2. Should file-backed changes be observed without restarting the application?
3. What caching, timeout, and stale-data behavior is expected for Kubernetes
   API calls?
4. What validation/error policy should apply to malformed manifests, duplicate
   ConfigMap keys, and large content payloads?
5. Should direct content resolution apply `IsPrivate`/`IsInternal` in addition
   to role checks?

## References

- HLD: `docs/high-level-design.md` — System Design
- EARS: `docs/intent/site-catalog/site-catalog-specs.md`
- Provider model and builder: `DigitalFortress.Web/Services/IDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/DigitalFortressDetails.cs`,
  `DigitalFortress.Web/Services/SiteInfo.cs`,
  `DigitalFortress.Web/Services/DigitalFortressProviderBuilder.cs`
- File and ZIP sources: `DigitalFortress.Web/Services/FileDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/FileDigitalFortressProviderExtensions.cs`,
  `DigitalFortress.Web/Services/ZipFileProvider.cs`,
  `DigitalFortress.Web/Services/SubdirectoryExtensions.cs`
- Kubernetes source: `DigitalFortress.Web/Services/KubernetesDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/KubernetesDigitalFortressProviderExtensions.cs`
- Site status: `DigitalFortress.Web/Services/ISiteStatusProvider.cs`,
  `DigitalFortress.Web/Services/KubernetesSiteStatusProvider.cs`
- Composition and content: `DigitalFortress.Web/Services/CompositeDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/SiteDetailsExtensions.cs`
- Client manifest: `DigitalFortress.Web/Services/ClientManifest.cs`,
  `DigitalFortress.Web.Tests/ClientManifestTests.cs`
- Examples and tests: `DigitalFortress.Web/sites/`,
  `DigitalFortress.Web.Tests/CompositeDigitalFortressProviderTests.cs`,
  `DigitalFortress.Web.Tests/KubernetesDigitalFortressProviderTests.cs`,
  `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`,
  `DigitalFortress.Web.Tests/SiteContentTests.cs`
- Deployment schema: `chart/templates/crds/digitalfortresssites.digitalfortress.swick.app.yaml`
