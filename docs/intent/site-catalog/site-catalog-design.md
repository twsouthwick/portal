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

## Pod-linked Sites (Owner-approved 2026-11-30)

The owner selected optional `spec.podSelector.matchLabels`, a nonempty map of
Kubernetes label keys to values, replacing `workloadRef` entirely. All labels
must match a pod in the DigitalFortressSite's `metadata.namespace`; namespace
overrides and other selector fields are unsupported. Label values may be empty
as Kubernetes permits; label keys and values must satisfy Kubernetes syntax.

The watcher lists and watches pods with that label selector in the resource
namespace. At least one matching pod must have
`status.phase: Running`, a `Ready` condition with `status: "True"`, and no
`metadata.deletionTimestamp`. Pending, unready, terminating, failed, and completed pods do not make a site
available. Initial paginated lists must be complete before publication.
Sites without a selector retain existing behavior and cause no pod reads.
No qualifying pods marks the site unavailable, but does not remove it from the
catalog or individual lookup. The provider sets `SiteInfo.IsAvailable` from its
status provider and still loads ConfigMap content. Role-authorized static
content remains accessible while the app is offline.

Empty or malformed selectors, invalid labels, missing namespace metadata, and
malformed pod-list responses are explicit errors. Legacy `workloadRef` is
rejected with migration guidance, rather than silently ignored. All pod API
errors, including 404, propagate; zero matches is a normal unavailable state,
not an API error or warning.
Duplicate DigitalFortressSite IDs remain errors even if one duplicate is unavailable.
Each request reads a synchronized snapshot; no scaling action or application
health probe is introduced. Pod readiness is not proof of end-to-end URL health.

The Kubernetes Deployment segment owns the matching optional CRD schema and
cluster-wide `list` and `watch` permissions for pods, removing the former workload reads.
The runtime validates selectors as well, so older CRDs or direct provider inputs cannot
silently bypass validation.

### Status Abstraction (Owner-approved)

`ISiteStatusProvider<TSite>` exposes asynchronous
`GetSiteStatusAsync(TSite, CancellationToken)` returning a shared `SiteStatus`
enum (`Available`, `Unavailable`). The Kubernetes implementation accepts
`KubernetesDigitalFortressSiteResource` and owns selector validation and evaluation
of synchronized pod observations.
Errors remain exceptions, not status values.
`KubernetesDigitalFortressProvider` accepts an injectable implementation, with a default
using the watcher, and uses its result for both catalog and individual lookup
paths. `SiteInfo.IsAvailable` defaults to true for file/ZIP and unselected
sites. The client manifest projects additive boolean `isAvailable` per site,
keeping schema version 1. Older manifests/caches without the field mean
available. Status changes affect ETags through the existing representation hash;
role filtering is unchanged. No public status endpoint is introduced.

## User Profile Contract and Provider (approved for issues #93 and #97)

Personal sites and preferences are stored in a separate account profile, not
in `DigitalFortressDetails`, `SiteInfo`, or the administrator-managed
`DigitalFortressSite` catalog. The initial versioned representation is:

```json
{
  "schemaVersion": 1,
  "instanceId": "server-controlled-opaque-id",
  "settings": {},
  "sites": {}
}
```

`instanceId` is returned by the server, immutable to callers, and used to
separate profile and offline-cache scope when one identity provider serves
multiple Digital Fortress instances.
`settings` is sparse: absence of `hideOfflineApps` means the default `false`,
while an explicit `false` is retained as a user value. `sites` is an
ID-keyed object. Each site has required `name` and absolute HTTP(S) `url`,
plus optional `description`, Bootstrap `icon`, and `categories`. Site UUIDs
are generated by the server on site creation; patches update or remove
existing sites rather than create IDs. Same-URL entries remain independent.
Combined catalog identity is `(source, id)` so a personal UUID cannot override or
inherit a managed site's authorization, content, apps, or usage counts.

Version 1 limits are 100 sites, 256 KiB serialized UTF-8 profile size
(measured on the complete representation including `instanceId`; a stored
profile that exceeds it on read is treated as invalid stored data), 120
characters for a name, 2048 UTF-8 bytes for a URL, 2000 bytes for a
description, 64 ASCII characters for an icon, and 20 categories of 64 bytes
each. Names and descriptions are trimmed; names must remain nonempty. URLs
are trimmed, must be absolute HTTP or HTTPS URIs without user information,
and are not fetched or otherwise rewritten. Icons are Bootstrap Icons CSS
classes using `bi` and a `bi-[a-z0-9-]+` token; arbitrary CSS classes and
remote asset URLs are rejected. Categories are trimmed and nonempty;
duplicates within a site are removed case-insensitively while preserving
first spelling and order. Across sites, exact case-sensitive category names
share a display group, matching both clients' existing behavior; case variants
remain separate. Category order remains alphabetical in web and first-seen in
native. Uncategorized personal sites use `Other`.

The backend-independent profile provider resolves profiles using the
server-selected stable instance ID and the validated issuer-plus-subject
identity described by Identity and Access. It exposes complete profile reads,
create-if-absent with profile and migration state, compare-and-update, and
reset operations. The Kubernetes provider stores the full versioned
representation and a fresh opaque
generation on every successful mutation. It uses Kubernetes resource-version
preconditions for atomic writes; a create race or stale update is an explicit
conflict, never last-write-wins. Reset keeps a tombstone/generation and
migration state so a prior ETag cannot become valid again and an old local
preference cannot be re-imported. Unsupported future profile versions are
preserved when safely understood or reject mutation explicitly; they are
never silently downgraded.

### Account-scoped profile invalidations (approved for issue #129)

The profile provider exposes a subscription bound to the same validated
issuer and subject and configured instance as its reads and writes. The
subscription carries only `changed` or `unavailable`, never profile content,
site identifiers, credentials, or usage data. Its account key is the same
opaque, length-delimited instance/issuer/subject hash used for the Kubernetes
resource name. A caller cannot select a different account. Each subscription
has one coalescing pending signal and limits changed notifications to one per
250 ms after its initial notification, so rapid writes cannot create an
unbounded refresh queue or rate.

One hosted watcher per server process lists the configured profile namespace,
then watches from the list resource version. It processes resource names and
versions only for routing; it does not retain profile contents from the list
or watch. Events for a resource notify only subscribers to its exact derived
name. Ordinary watch timeouts reconnect from the last cursor; expired cursors
cause a complete paginated relist. List, watch, decoding, permission, and
transport failures mark notification synchronization unavailable and retry
with bounded backoff. Initial synchronization and every recovery signal all
active subscriptions to re-read, whether or not a particular profile changed
while disconnected. This signal describes monitor recovery, not another
account's activity. Managed-catalog state and its change token are independent.

Subscribe before the initial profile read. The initial signal and every
reconnection require a fresh `GET`; a signal arriving during a read requires
another read. A consumer must serialize reads or discard obsolete responses,
and must discard responses and subscriptions when its account or instance
changes. Profile ETags are opaque equality validators, not ordered revisions:
conditional writes use the latest accepted ETag and stale writes refetch and
require an explicit retry. The in-process subscription is disposed on circuit
disposal, sign-out, or account change. Browser presentation is specified in
the Digital Fortress Experience design; native presentation is separate work
in #130.

JSON Merge Patch applies only to allowed client-editable profile fields:
omitted keys are unchanged, `null` removes an optional setting or site,
arrays replace as a whole, and literal JSON null is not a persisted value.
The patch root must be an object. Unknown/server-owned keys are rejected even
when their value is null. The complete candidate profile is validated and
size-checked before one atomic provider write. `GET /api/profile` returns the
effective profile and its strong ETag; it does not create durable state just
to serve an empty profile. A first mutation conditional on the empty-state
ETag uses create-if-absent. Conditional `DELETE /api/profile` returns the
profile to empty user-editable fields without deleting its generation.

A null `settings` or `sites` member clears that editable map; the stable
representation still contains both objects. Clearing `settings` is an
intentional preference removal and prevents later legacy imports. Normalization
applies only to supplied site fields, preserving untouched data during partial
updates. Compatible unknown stored fields are preserved; unknown editable
request keys and unsupported stored schemas fail explicitly.

The existing local Hide offline apps migration is distinct from the consent
based Most Used history import in #126. A client submits the legacy boolean
through `POST /api/profile/migrations/hide-offline-apps`, with a
client-generated migration ID and the current `If-Match`. The operation is
atomic: if `hideOfflineApps` is already set or intentionally reset, it
preserves the current state and records a safe skip; otherwise it stores the
submitted value, including `false`, and records successful import. An explicit
removal of the preference or a whole-profile reset records migration
protection even if no earlier import was attempted. The provider accepts
migration state on create as well as update, so the first import and its
replay record are persisted in the same create-if-absent write. The result
and migration ID are retained server-side so a retry with the same ID and
body is repeat-safe; a reused ID with a different body is rejected.
Idempotency replay is checked
before the `If-Match` comparison so a lost successful response can be
recovered even after the profile ETag advances. A replay returns the recorded
outcome with the current profile and ETag, not an earlier profile. Reset
preserves recorded migration outcomes. Clients retain the local value until
import or safe skip is confirmed, then remove the legacy key and persist a
terminal local migration marker. They attempt the migration at most once per local store,
not again after switching account or instance. If the operation outcome is
uncertain, the client can retry the same ID only for the original account and
instance; after switching context, it marks the local migration as abandoned
and never sends that value to the new account. A missing local key is a
terminal safe skip for that local store and does not create a server profile
or prevent another device from migrating its value.

## Account Site Usage Contract (approved under owner delegation; issue #126)

Most Used counts are stored separately from the profile so frequent launches do
not change profile ETags, cause profile write conflicts, or publish #129 profile
invalidations. The backend-independent `IUserSiteUsageStore` resolves the same
instance-and-identity scope as the profile provider and holds one usage state
per account:

- `counts`: an object from a source-qualified key to a positive 32-bit count.
  Keys are `managed:<id>` or `personal:<id>`, where the ID is nonempty, at most
  256 characters, and has no control characters. At most 500 keys are stored;
  when an update exceeds that, the lowest counts (ties by ordinal key) are
  removed. Counts saturate at the 32-bit maximum instead of overflowing.
- `operations`: the version 7 UUIDs of the 128 most recently applied launch
  batches.
- `evictedThrough`: the latest UUIDv7 generation time, in Unix milliseconds,
  among batch UUIDs evicted from `operations`.

No URLs, names, launch timestamps, or browser identifiers are stored.

`UserSiteUsageService` exposes the operations used by the browser circuit and
is shaped for a later authenticated native endpoint:

- **Read** returns the account's counts, or no counts when no state exists.
- **Record** applies a batch identified by a client UUID. A batch has 1 to 100
  keys with increments from 1 to 10,000. A batch whose UUID is in `operations`
  is a replay: it returns the current counts without adding again. A batch
  whose UUID is absent but was generated no later than `evictedThrough` may be
  an evicted replay, so it is rejected as a conflict instead of counted again;
  a fresh batch from a lagging clock may be lost, which is preferred to double
  counting.
- **Clear** removes all counts and keeps `operations`, so replaying an
  earlier batch cannot restore cleared counts.

Counts from the earlier browser-local click tracker are not imported; account
counts start empty (owner decision).

Every mutation is a pure function applied by read-modify-write with the
store's optimistic concurrency: create-if-absent or a resource-version
conditional replace. A concurrent create or update is retried from a fresh read
up to five times before reporting a conflict, so concurrent tabs and server
replicas neither lose nor duplicate increments. Invalid requests are rejected
before storage. Storage that is unconfigured or unavailable reports unavailable
rather than falling back to memory. Stored data with the wrong scope or invalid
shape is reported as invalid data and is not overwritten.

## Live Kubernetes Snapshots (owner-approved design, 2026-11-30)

**Confirmed direction:** the owner selected a `BackgroundService`, in-memory
snapshots, and `IChangeToken` propagation. Watches include DigitalFortressSites,
referenced ConfigMaps, and selected pods. Both client experiences update
live, and synchronization failures fail closed. The owner approved selector-based
pod watches during the merge with main. The owner approved the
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

Referenced ConfigMaps have deduplicated namespaced list/watch subscriptions
filtered by `metadata.name`; selected pods use deduplicated subscriptions keyed
by namespace and canonical label selector. Adding or changing a
reference starts its subscription before publishing the dependent site;
removing the last reference retires it. Subscription generations prevent
retired watchers from publishing late events. No ready matching pod marks the
site offline without removing it; missing required ConfigMap content remains
an error. Watches also observe later creation of an initially missing object.
Content subscriptions remain required for offline sites.

The service builds fully materialized, read-only snapshots containing site
metadata, pod-derived availability, and ConfigMap-backed content bytes.
The default status evaluator uses synchronized pod data, while the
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
filtering, offline-site semantics, and file-source refresh behavior remain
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
| Site | `isAvailable` | Current pod availability; defaults to true without a selector |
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
| Common metadata shape | Map all providers to `SiteInfo`. **[inferred]** | Provider-specific UI models. | UI consumes one model (`DigitalFortress.Core/SiteInfo.cs`). |
| Duplicate resolution | Registration order, first match wins; the file source is registered before Kubernetes, so file entries and file Digital Fortress metadata win. **[owner-approved; issue #113]** | Merge or reject duplicate IDs; prefer Kubernetes. | A file entry lets an operator override a cluster-defined site without editing the cluster (`CompositeDigitalFortressProvider`, `DigitalFortress.Web/Program.cs`). |
| File refresh | Parse file manifests once at startup; changes take effect after restart. **[owner-approved; issue #113]** | Reload each request or watch for changes. | File sources are operator-deployed configuration; restart keeps the catalog consistent with the deployed directory or ZIP (README). |
| Kubernetes reads | One hosted service lists and watches sites, ConfigMaps, and pods and publishes complete snapshots; unavailable synchronization returns explicit unavailability rather than stale data. **[owner-approved 2026-11-30; issue #113]** | Query per request; a separate synchronization process. | Live watches refresh the catalog without restarts and without per-request API calls (SITE-030–SITE-036). |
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

1. What validation/error policy should apply to malformed manifests, duplicate
   ConfigMap keys, and large content payloads?

## References

- HLD: `docs/high-level-design.md` — System Design
- EARS: `docs/intent/site-catalog/site-catalog-specs.md`
- Provider model and builder: `DigitalFortress.Core/IDigitalFortressProvider.cs`,
  `DigitalFortress.Core/DigitalFortressDetails.cs`,
  `DigitalFortress.Core/SiteInfo.cs`,
  `DigitalFortress.Core/DigitalFortressProviderBuilder.cs`
- File and ZIP sources: `DigitalFortress.Web/Services/FileDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/FileDigitalFortressProviderExtensions.cs`,
  `DigitalFortress.Web/Services/ZipFileProvider.cs`,
  `DigitalFortress.Web/Services/SubdirectoryExtensions.cs`
- Kubernetes source: `DigitalFortress.Kubernetes/KubernetesDigitalFortressProvider.cs`,
  `DigitalFortress.Kubernetes/KubernetesDigitalFortressProviderExtensions.cs`
- Site status: `DigitalFortress.Core/ISiteStatusProvider.cs`,
  `DigitalFortress.Kubernetes/KubernetesSiteStatusProvider.cs`
- Composition and content: `DigitalFortress.Web/Services/CompositeDigitalFortressProvider.cs`,
  `DigitalFortress.Web/Services/SiteDetailsExtensions.cs`
- Client manifest: `DigitalFortress.Web/Services/ClientManifest.cs`,
  `DigitalFortress.Web.Tests/ClientManifestTests.cs`
- Examples and tests: `DigitalFortress.Web/sites/`,
  `DigitalFortress.Web.Tests/CompositeDigitalFortressProviderTests.cs`,
  `DigitalFortress.Kubernetes.Tests/KubernetesDigitalFortressProviderTests.cs`,
  `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`,
  `DigitalFortress.Kubernetes.Tests/KubernetesProviderRegistrationTests.cs`,
  `DigitalFortress.Web.Tests/SiteContentTests.cs`
- Deployment schema: `chart/files/digitalfortresssites.digitalfortress.swick.app.yaml`
