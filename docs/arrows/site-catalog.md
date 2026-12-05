# Arrow: Site Catalog

Loads, composes, maps, and serves site metadata and content from file, ZIP, and
Kubernetes sources.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#108](https://github.com/twsouthwick/portal/issues/108). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — Approach and System Design

### LLD
- `docs/intent/site-catalog/site-catalog-design.md`

### EARS
- `docs/intent/site-catalog/site-catalog-specs.md`

### Tests
- `DigitalFortress.Web.Tests/ClientManifestTests.cs`
- `DigitalFortress.Web.Tests/ClientManifestEndpointTests.cs`
- `DigitalFortress.Web.Tests/CompositeDigitalFortressProviderTests.cs`
- `DigitalFortress.Kubernetes.Tests/KubernetesDigitalFortressProviderTests.cs`
- `DigitalFortress.AotSmokeTests/Program.cs`
- `DigitalFortress.Kubernetes.Tests/KubernetesPodStatusTests.cs`
- `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`
- `DigitalFortress.Kubernetes.Tests/KubernetesProviderRegistrationTests.cs`
- `DigitalFortress.Web.Tests/SiteContentTests.cs`
- `DigitalFortress.Web.Tests/KubernetesUserProfileProviderTests.cs`
- `DigitalFortress.Web.Tests/UserProfileEndpointTests.cs`
- `DigitalFortress.Web.Tests/UserProfileChangeTests.cs`
- `DigitalFortress.Web.Tests/SiteUsageTests.cs`

### Code
- `DigitalFortress.Web/Services/`
- `DigitalFortress.Web/Services/UserProfileProvider.cs`
- `DigitalFortress.Web/Services/UserProfileChangeNotifications.cs`
- `DigitalFortress.Web/Services/UserProfileService.cs`
- `DigitalFortress.Web/Services/UserProfileValidation.cs`
- `DigitalFortress.Web/Services/UserSiteUsageStore.cs`
- `DigitalFortress.Web/Services/UserSiteUsageService.cs`
- `DigitalFortress.Web/Program.cs`
- `DigitalFortress.Web/sites/`
- `chart/files/digitalfortresssites.digitalfortress.swick.app.yaml`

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

| Category | Spec IDs |
|---|---|
| File/ZIP loading, composition, Kubernetes mapping, content | SITE-001, SITE-002, SITE-003, SITE-004, SITE-005, SITE-006, SITE-007, SITE-008, SITE-009 |
| Client manifest contract | SITE-010, SITE-011, SITE-012, SITE-013, SITE-014, SITE-015, SITE-016, SITE-017, SITE-018, SITE-019 |
| Cross-namespace duplicate rejection | SITE-020 |
| Pod availability and status abstraction | SITE-021, SITE-022, SITE-023, SITE-024, SITE-025, SITE-026 |
| Home-network manifest configuration | SITE-027, SITE-028, SITE-029 |
| Live snapshots and change tokens | SITE-030, SITE-031, SITE-032, SITE-033, SITE-034, SITE-035, SITE-036 |
| Retained offline sites and additive availability | SITE-037 |
| User profile contract and provider | SITE-038–SITE-048 |
| Account Most Used counts | SITE-049–SITE-053 |

## Key Findings

1. File sources are registered before Kubernetes, and the composite keeps the
   first case-insensitive ID match (`DigitalFortress.Web/Program.cs:89`,
   `DigitalFortress.Web/Services/CompositeDigitalFortressProvider.cs:10-45`).
2. Kubernetes metadata and referenced ConfigMap entries map into `SiteInfo`
   (`DigitalFortress.Kubernetes/KubernetesDigitalFortressProvider.cs`).
3. File loading is cached by the provider instance; Kubernetes catalog reads
   use snapshots maintained by a background watcher.
4. The Kubernetes watcher uses cluster-wide list/watch endpoints. Content
   references resolve in each DigitalFortressSite's namespace, and duplicate
   IDs across namespaces are rejected.
5. Optional `podSelector.matchLabels` resolves in each DigitalFortressSite's
   namespace. At least one Running, Ready, non-terminating pod makes the site
   available; otherwise the catalog, manifest, lookup, and role-authorized
   content retain it with availability false. Legacy `workloadRef` is rejected
   with migration guidance. Pod API failures remain errors rather than an
   offline result.
