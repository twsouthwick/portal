# Arrow: Site Catalog

Loads, composes, maps, and serves site metadata and content from file, ZIP, and
Kubernetes sources.

## Status

**MAPPED** — first reconstructed 2026-11-27. Nine EARS requirements describe
observed behavior; precedence and refresh policy remain owner decisions. The
owner-approved client manifest contract and issue #7 endpoint behavior
(SITE-010–SITE-019) are implemented; provider precedence and runtime refresh
remain owner decisions.
The owner-approved all-namespace Kubernetes scope (SITE-005, SITE-007,
SITE-020) is implemented with targeted provider and registration coverage.
Owner-approved pod-label linkage and the injectable status abstraction
(SITE-021–026), with retained offline sites and additive manifest availability
(SITE-037), are implemented with provider, DI, manifest, ETag, and
content-authorization coverage; live cluster pod reads remain unverified.
The owner-approved home-network manifest extension (SITE-027–029) is
implemented with provider, endpoint, and authorization tests. ZIP-backed
CIDR configuration has been checked manually; automated coverage is pending.
On 2026-11-30 the owner approved the BackgroundService/IChangeToken live-snapshot
design. New SITE-030–036 and revised SITE-005/SITE-022/SITE-023/SITE-026 are
implemented by `KubernetesCatalogWatcher` and `KubernetesCatalogSnapshotStore`
with fake-API watcher tests; live cluster watch behavior remains unverified.

## References

### HLD
- `docs/high-level-design.md` — Approach and System Design

### LLD
- `docs/intent/site-catalog/site-catalog-design.md`

### EARS
- `docs/intent/site-catalog/site-catalog-specs.md` — 37 specs

### Tests
- `DigitalFortress.Web.Tests/ClientManifestTests.cs`
- `DigitalFortress.Web.Tests/ClientManifestEndpointTests.cs`
- `DigitalFortress.Web.Tests/CompositeDigitalFortressProviderTests.cs`
- `DigitalFortress.Web.Tests/KubernetesDigitalFortressProviderTests.cs`
- `DigitalFortress.Web.Tests/KubernetesPodStatusTests.cs`
- `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`
- `DigitalFortress.Web.Tests/SiteContentTests.cs`

### Code
- `DigitalFortress.Web/Services/`
- `DigitalFortress.Web/Program.cs`
- `DigitalFortress.Web/sites/`
- `chart/templates/crds/digitalfortresssites.digitalfortress.swick.app.yaml`

## Architecture

**Purpose:** Normalize site definitions and content into the Digital Fortress's common
model and supply resources to the UI and content endpoint.

**Key components:** File and ZIP providers; Kubernetes `DigitalFortressSite` and
ConfigMap provider; `CompositeDigitalFortressProvider`; common `SiteInfo` model;
authenticated static-content endpoint; versioned client manifest projection.
`ISiteStatusProvider<TSite>` separates availability evaluation from catalog
mapping; `KubernetesSiteStatusProvider` checks same-namespace labeled pods for
Running, Ready=True, and a missing deletion timestamp.

## Spec Coverage

| Category | Spec IDs | Implemented | Deferred | Gaps |
|---|---|---:|---:|---:|
| File/ZIP loading, composition, Kubernetes mapping, content | SITE-001, SITE-002, SITE-003, SITE-004, SITE-005, SITE-006, SITE-007, SITE-008, SITE-009 | 9 | 0 | 0 known implementation gaps |
| Client manifest contract | SITE-010, SITE-011, SITE-012, SITE-013, SITE-014, SITE-015, SITE-016, SITE-017, SITE-018, SITE-019 | 10 | 0 | 0 known implementation gaps |
| Cross-namespace duplicate rejection | SITE-020 | 1 | 0 | 0 known implementation gaps |
| Pod availability and status abstraction | SITE-021, SITE-022, SITE-023, SITE-024, SITE-025, SITE-026 | 6 | 0 | Live cluster pod reads unverified |
| Home-network manifest configuration | SITE-027, SITE-028, SITE-029 | 3 | 0 | ZIP-backed configuration checked manually; automated regression pending |
| Live snapshots and change tokens | SITE-030, SITE-031, SITE-032, SITE-033, SITE-034, SITE-035, SITE-036 | 7 | 0 | Fake-API tests cover relist, resource-version expiry, dependency subscriptions, and fail-closed states; live cluster unverified |
| Retained offline sites and additive availability | SITE-037 | 1 | 0 | Provider, projection, ETag, and authorization regressions pass |

**Traceability:** Provider and content tests cover portions of SITE-001–009,
with citations for SITE-005 and SITE-007; the other requirements in that range
still lack annotations. Cross-namespace duplicate tests and provider entry
points cite SITE-020. Client manifest code and tests cite SITE-010–019 with
`@spec`. The counts reflect source reconstruction, not
mechanically checked test coverage.
Pod status code and tests cite SITE-021–026; DI registration tests cite
SITE-026. Catalog, manifest, ETag, and content-authorization regressions cite
SITE-037.
Home-network file loading, projection, endpoint, and authorization tests cite
SITE-027–029; loading, validation, and projection entry points cite the
corresponding requirements.

## Key Findings

1. File sources are registered before Kubernetes, and the composite keeps the
   first case-insensitive ID match (`DigitalFortress.Web/Program.cs:89`,
   `DigitalFortress.Web/Services/CompositeDigitalFortressProvider.cs:10-45`).
2. Kubernetes metadata and referenced ConfigMap entries map into `SiteInfo`
   (`DigitalFortress.Web/Services/KubernetesDigitalFortressProvider.cs`).
3. File loading is cached by the provider instance; Kubernetes calls are
   performed by the provider at read time. Refresh/caching expectations are
   not specified.
4. Kubernetes catalog loading and individual lookup use the cluster-wide list
   endpoint. Content references resolve in each DigitalFortressSite's namespace, and
   duplicate IDs across namespaces are rejected.
5. Optional `podSelector.matchLabels` resolves in each DigitalFortressSite's
   namespace. At least one Running, Ready, non-terminating pod makes the site
   available; otherwise the catalog, manifest, lookup, and role-authorized
   content retain it with availability false. Legacy `workloadRef` is rejected
   with migration guidance. Pod API failures remain errors rather than an
   offline result.

## Work Required

### Must Fix
1. No confirmed implementation defect is asserted by this mapping.

### Should Fix
1. Confirm duplicate precedence, source refresh, error, and content-size
   expectations.
2. Add `@spec` citations when corresponding code or tests are next changed.
3. Add an automated regression for ZIP-backed home-network configuration.

### Nice to Have
1. Add targeted tests for malformed manifests and ConfigMap key edge cases.
