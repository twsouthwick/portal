# Arrow: Kubernetes Deployment

Helm packaging, `DigitalFortressSite` schema, Kubernetes permissions, and container
configuration for the Digital Fortress.

## Status

**MAPPED** — first reconstructed 2026-11-27. Eight EARS requirements capture the
checked-in chart; production operations are not fully specified.
The owner-approved cluster-wide permissions and removal of namespace filtering
(K8S-002, K8S-003) are implemented and checked with rendered-chart tests.
Optional pod-label selectors and list/watch pod permissions
(K8S-009, K8S-010) are implemented with rendered-chart coverage. A disposable
Kubernetes v1.34.2 API server admitted the CRD and passed 20 dry-run validation
cases; production cluster reads remain unverified. Owner-approved operator
configuration (K8S-012–018, 2026-11-30) adds a kept, optional CRD, native OIDC,
extra environment/volumes, pod metadata, resources, probes, pull secrets, and
finer RBAC, with rendered-chart coverage only.

## References

### HLD
- `docs/high-level-design.md` — System Design and Open Questions

### LLD
- `docs/intent/kubernetes-deployment/kubernetes-deployment-design.md`

### EARS
- `docs/intent/kubernetes-deployment/kubernetes-deployment-specs.md` — 18 specs

### Tests
- `DigitalFortress.Web.Tests/KubernetesDigitalFortressProviderTests.cs`
- `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`
- CI Helm lint: `.github/workflows/build.yaml`
- Chart release assertions: `.github/scripts/release-workflow.test.mjs`

### Code
- `chart/`
- `DigitalFortress.Web/DigitalFortress.Web.csproj`
- `DigitalFortress.Web/Services/KubernetesDigitalFortressProvider.cs`

## Architecture

**Purpose:** Install the Digital Fortress web service and configure its cluster-wide
Kubernetes catalog integration.

**Key components:** Helm chart metadata and values; Deployment and Service;
ServiceAccount, ClusterRole, and ClusterRoleBinding; namespaced `DigitalFortressSite`
CRD; optional example ConfigMap and resource; web container port 8080.
Operator guide: `docs/deployment.md`.

## Spec Coverage

| Category | Spec IDs | Implemented | Deferred | Gaps |
|---|---|---:|---:|---:|
| Chart, runtime values, RBAC, CRD, examples | K8S-001, K8S-002, K8S-003, K8S-004, K8S-005, K8S-006 | 6 | 0 | No provider-toggle value |
| Approved release image pinning | K8S-007 | 0 | 1 | Template and local test exist; hosted chart packaging remains unverified |
| Reverse-proxy forwarded headers | K8S-008 | 1 | 0 | Trusts any proxy; Digital Fortress must be reachable only through the ingress |
| Pod selector schema and list/watch permissions | K8S-009, K8S-010 | 2 | 0 | Local API-server admission checked; live cluster watches unverified |
| Watch permission boundaries and upgrade guidance | K8S-011 | 1 | 0 | Rendered chart asserts no Secret or write verbs; live cluster RBAC unverified |
| Operator configuration | K8S-012, K8S-013, K8S-014, K8S-015, K8S-016, K8S-017, K8S-018 | 7 | 0 | Rendered-chart tests only; uninstall retention and namespaced Roles unverified on a live cluster |

**Traceability:** Templates and release workflow tests cite K8S-002, K8S-003,
K8S-007 through K8S-018. No production cluster behavior is claimed as tested by
chart lint.

## Key Findings

1. The chart deploys the application on container port 8080 (Service port
   8081) and defaults to one replica. Before 2026-11-27 it targeted 8081,
   where the image does not listen
   (`chart/templates/deployment.yaml:1-35`, `chart/values.yaml:1-19`).
2. RBAC allows cluster-wide list/watch on DigitalFortressSites, pods, and ConfigMaps,
   bound to the release's service account (`chart/templates/rbac.yaml`).
3. The CRD constrains site metadata and app/content references
   (`chart/files/digitalfortresssites.digitalfortress.swick.app.yaml:1-86`).
4. Pod selectors require valid nonempty `matchLabels` in the resource's own
   namespace. The chart grants core `pods` `list` instead of apps workload
   permissions; the CRD rejects namespace overrides and removed `workloadRef`,
   including explicit null.

## Work Required

### Must Fix
1. None known after the 2026-11-27 port and forwarded-header fixes.

### Should Fix
1. Confirm scale, ingress, and provider-toggle requirements (LLD open
   questions 1, 5, and 7).
2. Assess the operational implications of cluster-wide discovery and RBAC.

### Nice to Have
1. Exercise installation and pod reads against a disposable Kubernetes cluster;
   the isolated API-server check covered CRD admission only.
