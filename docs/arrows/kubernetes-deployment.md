# Arrow: Kubernetes Deployment

Helm packaging, `DigitalFortressSite` schema, Kubernetes permissions, and container
configuration for the Digital Fortress.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#110](https://github.com/twsouthwick/portal/issues/110). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — System Design and Open Questions

### LLD
- `docs/intent/kubernetes-deployment/kubernetes-deployment-design.md`

### EARS
- `docs/intent/kubernetes-deployment/kubernetes-deployment-specs.md` — K8S-001–K8S-038

### Tests
- `DigitalFortress.Kubernetes.Tests/KubernetesDigitalFortressProviderTests.cs`
- `DigitalFortress.Kubernetes.Tests/KubernetesProviderRegistrationTests.cs`
- CI Helm lint: `.github/workflows/build.yaml`
- Chart release assertions: `.github/scripts/release-workflow.test.mjs`

### Code
- `chart/`
- `DigitalFortress.Web/DigitalFortress.Web.csproj`
- `DigitalFortress.Kubernetes/KubernetesDigitalFortressProvider.cs`
- `DigitalFortress.Kubernetes/KubernetesResourceClient.cs`
- `DigitalFortress.Web/Services/UserProfileChangeNotifications.cs`
- `DigitalFortress.Web/Services/UserSiteUsageStore.cs`

## Architecture

**Purpose:** Install the Digital Fortress web service and configure its cluster-wide
Kubernetes catalog integration.

**Key components:** Helm chart metadata and values; Deployment and Service;
ServiceAccount, ClusterRole, and ClusterRoleBinding; namespaced `DigitalFortressSite`
CRD; optional example ConfigMap and resource; web container port 8080.
Operator guide: `docs/deployment.md`.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| Chart, runtime values, RBAC, CRD, examples | K8S-001, K8S-002, K8S-003, K8S-004, K8S-005, K8S-006 |
| Approved release image pinning | K8S-007 |
| Reverse-proxy forwarded headers | K8S-008 |
| Pod selector schema and list/watch permissions | K8S-009, K8S-010 |
| Watch permission boundaries and upgrade guidance | K8S-011 |
| Operator configuration | K8S-012, K8S-013, K8S-014, K8S-015, K8S-017, K8S-018 |
| Kubernetes provider activation and plain-manifest release policy | K8S-019, K8S-020 |
| Scaling, Data Protection key storage, and image pulls | K8S-021, K8S-022, K8S-023 |
| User profile storage | K8S-024–K8S-032 |
| Most Used usage storage | K8S-033–K8S-035 |
| Restricted pod defaults, resources, and probes | K8S-016, K8S-036, K8S-037, K8S-038 |

## Key Findings

1. The chart deploys the application on container port 8080 (Service port
   8081), defaults to one replica, and enables a retained Secret-backed key
   ring. Before 2026-11-27 it targeted 8081, where the image does not listen
   (`chart/templates/deployment.yaml:1-35`, `chart/values.yaml:1-19`).
2. RBAC defaults to cluster-wide list/watch on DigitalFortressSites, pods, and
   ConfigMaps, bound to the release's service account; ConfigMap and pod reads
   can instead be scoped to selected namespaces (`chart/templates/rbac.yaml`).
3. The CRD constrains site metadata and app/content references
   (`chart/files/digitalfortresssites.digitalfortress.swick.app.yaml:1-86`).
4. Pod selectors require valid nonempty `matchLabels` in the resource's own
   namespace. The chart grants core `pods` list/watch instead of apps workload
   permissions; the CRD rejects namespace overrides and removed `workloadRef`,
   including explicit null.
