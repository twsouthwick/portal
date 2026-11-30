---
parent: high-level-design
prefix: K8S
---
# Kubernetes Deployment

## Context and Design Philosophy

The Helm chart deploys the existing Digital Fortress web container and configures the
Kubernetes API resources that feed its site catalog. It owns the namespaced
`DigitalFortressSite` CRD, service account, permissions, service, and example resources.
This is the deployment behavior represented by the checked-in chart; cluster
operations beyond it are not assumed.

## Chart and Runtime Configuration

Chart values configure the image, service type/port, OIDC authority and
existing-secret name, example resources, and RBAC. The deployment sets OIDC
environment variables and exposes container port 8080, the port the image's
base `ASPNETCORE_HTTP_PORTS` setting makes Kestrel listen on. The Service keeps
its default port 8081 and targets container port 8080. Unless
`forwardedHeaders.enabled` is false, the deployment sets
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`; behind a TLS-terminating ingress,
Digital Fortress otherwise builds an `http://` OIDC `redirect_uri` and sees the proxy
address instead of the client address. The chart defaults to one replica and
ClusterIP.

## Approved Release Versioning

The chart's `version` and `appVersion` follow the MinVer version produced by
the release workflow. Unless a user explicitly overrides `image.tag`, the
Deployment uses `appVersion` as its image tag. Stable chart versions therefore
deploy the matching stable image by default, while main-branch prerelease
charts deploy the matching versioned development image rather than a mutable
`latest` tag.

The CRD defines namespaced DigitalFortressSite objects and a schema for site metadata,
apps, roles, visibility flags, and optional ConfigMap content references.
The owner-approved RBAC uses a ClusterRole and ClusterRoleBinding to grant the
release's service account permission to list DigitalFortressSites and get ConfigMaps
across all namespaces. Cluster-scoped permission names include the release
namespace and name so identically named releases in different namespaces do
not collide. The deployment no longer sets `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE`.
Operators disabling chart RBAC must supply equivalent permissions themselves.

## Workload References (Owner-approved)

The optional DigitalFortressSite `spec.workloadRef` object contains required `kind` and
`name` fields. `kind` is one of `Deployment`, `StatefulSet`, or `ReplicaSet`
(`apps/v1`); `name` is a Kubernetes DNS-subdomain name. No namespace override is
supported: the Site Catalog segment resolves workloads in the DigitalFortressSite's
namespace and filters sites using desired replicas.
The CRD declares an optional but forbidden `namespace` field with a CEL
validation rejecting its presence; ordinary undeclared fields follow Kubernetes
schema pruning. The runtime rejects all unexpected reference fields.

Chart RBAC adds cluster-wide `get` on `apps` resources `deployments`,
`statefulsets`, and `replicasets`. It adds no list, watch, or write permissions
for workloads. With RBAC disabled, operators must supply these reads
externally. Existing DigitalFortressSite list and ConfigMap get permissions remain
unchanged. Upgrading existing installations requires updating both CRD and
RBAC before adding references.

## Watch Permissions (owner-approved design, 2026-11-30)

The owner selected watching site resources and their referenced ConfigMaps and
workloads. The approved ClusterRole adds `watch` to DigitalFortressSite `list`
and adds `list`/`watch` to the existing ConfigMap and supported-workload `get`
permissions. No Secret or write permissions are introduced.

Dependency subscriptions use same-namespace, name-filtered reads and retain
only referenced objects, but the chart role grants these verbs cluster-wide;
field selectors do not narrow the RBAC grant. This expands permission to list
and watch ConfigMap data, an operational consideration for chart upgrades.
Externally managed RBAC needs matching updates before deploying the watcher.
Permission failures are explicit synchronization failures, not an empty
catalog. No CRD schema change is proposed. The owner approved these details;
they are implemented and supersede the GET-only workload policy above.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Deployment format | Helm chart packages the web deployment and Kubernetes catalog resources. **[inferred]** | Raw manifests or an operator. | The tracked chart templates define this interface. |
| Service exposure | ClusterIP service on port 8081 targeting container port 8080. **[proposed 2026-11-27]** | Override `ASPNETCORE_HTTP_PORTS` to 8081. | The image listens on 8080 by default; targeting it avoids a chart-only port override and matches the Docker example. |
| Forwarded headers | Enabled by default through `ASPNETCORE_FORWARDEDHEADERS_ENABLED`. **[proposed 2026-11-27]** | Configure explicit known proxies in code. | Digital Fortress is expected behind an ingress that terminates TLS. The ASP.NET Core switch trusts forwarded headers from any source, so Digital Fortress must be reachable only through that proxy. |
| Kubernetes permissions | **Owner-approved:** cluster-wide DigitalFortressSite list and ConfigMap get, bound to the release's service account. | Restrict catalog discovery to the release namespace. | The web catalog discovers resources in every namespace and resolves content in each resource's namespace; no extra verbs are needed. |
| Secret handling | OIDC secret is supplied by a pre-existing Kubernetes Secret. **[inferred]** | Store secret material in chart values. | The deployment references secret keys rather than embedding a value. |
| Default image tag | **Owner-approved:** use chart `appVersion` unless `image.tag` is explicitly overridden. | Default to floating `latest`. | A chart installation resolves to the image version packaged by that chart, while allowing intentional overrides. |

## Open Questions & Future Decisions

### Deferred

1. Should production deployments expose probes, resource requests/limits,
   autoscaling, disruption budgets, ingress, or image-pull secrets?
2. Should RBAC include `watch` or `get` for DigitalFortressSites for the provider's
   intended update behavior?
3. The chart's CRD permits an empty app store value while the chart README
   describes a fixed set of values; which contract is intended?
4. Resolved 2026-11-27: the image listens on 8080; the chart now targets it.
5. Should the chart support `SITE_PATH` volumes, extra environment variables,
   probes, and disabling the Kubernetes provider for file-only deployments?
   See `docs/deployment.md` for current workarounds.
6. Resolved: `DigitalFortressSite` discovery spans all namespaces, with no namespace
   filter; `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` is no longer used.
7. Should the CRD and RBAC be published as versioned plain-manifest release
   assets? The CRD is installed as a regular chart template and is deleted on
   `helm uninstall`.

## References

- HLD: `docs/high-level-design.md` — System Design
- EARS: `docs/intent/kubernetes-deployment/kubernetes-deployment-specs.md`
- Chart definition and values: `chart/Chart.yaml`, `chart/values.yaml`,
  `chart/README.md`
- Templates: `chart/templates/`
- Web container configuration: `DigitalFortress.Web/DigitalFortress.Web.csproj`
- Kubernetes provider contract: `DigitalFortress.Web/Services/KubernetesDigitalFortressProvider.cs`
- Site provider tests: `DigitalFortress.Web.Tests/KubernetesDigitalFortressProviderTests.cs`,
  `DigitalFortress.Web.Tests/DigitalFortressProviderRegistrationTests.cs`
- Chart release test: `.github/scripts/release-workflow.test.mjs`
