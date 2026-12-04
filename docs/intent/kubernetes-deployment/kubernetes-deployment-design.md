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
existing-secret name, example resources, RBAC, and the operator settings in
[Operator Configuration](#operator-configuration-owner-approved-2026-11-30).
`replicaCount` defaults to one. The proposed multi-replica configuration requires
an opt-in Data Protection key-ring Secret; requests still require an external
ingress or proxy configured for SignalR session affinity.
The deployment sets OIDC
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
By default, the owner-approved RBAC uses a ClusterRole and ClusterRoleBinding to grant the
release's service account permission to list DigitalFortressSites and get ConfigMaps
across all namespaces. Cluster-scoped permission names include the release
namespace and name so identically named releases in different namespaces do
not collide. The deployment no longer sets `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE`.
Operators disabling chart RBAC must supply equivalent permissions themselves.

## Pod Selectors (Owner-approved 2026-11-30)

Optional `spec.podSelector` contains required `matchLabels`, a nonempty map of
valid Kubernetes label keys and values. The Site Catalog segment lists matching
pods only in the DigitalFortressSite's namespace and marks the site available
when at least one Running, Ready, non-terminating pod exists. Offline sites
remain visible unless the user hides them. Namespace overrides are rejected by CEL
and runtime validation. Other undeclared fields follow Kubernetes schema
pruning; the runtime rejects unexpected selector fields.

This replaces `workloadRef`, not an additional availability mode. The CRD
explicitly rejects legacy references to prevent schema pruning from silently
removing availability filtering; the runtime likewise reports migration errors.
Operators must replace references with labels already present on their pods.

Chart RBAC adds cluster-wide core `pods` `list` and `watch` permissions and removes
`apps` deployment, statefulset, and replicaset reads. It adds no pod get,
or write permissions. With RBAC disabled, operators must supply pod list/watch
externally. Existing DigitalFortressSite list and ConfigMap get permissions remain
unchanged. Upgrading existing installations requires updating CRD, RBAC, and
site resources together; existing stored legacy resources fail loading until
migrated.

## Watch Permissions (owner-approved design, 2026-11-30)

The owner selected watching site resources, their referenced ConfigMaps, and
pods matching their selectors. By default, the ClusterRole grants `list` and
`watch` on DigitalFortressSites, ConfigMaps, and pods. No Secret or write
permissions are introduced.

Dependency subscriptions use same-namespace, name-filtered ConfigMap reads and
label-filtered pod reads, but the chart role grants these verbs cluster-wide;
selectors do not narrow the RBAC grant. This expands permission to list
and watch ConfigMap data, an operational consideration for chart upgrades.
Externally managed RBAC needs matching updates before deploying the watcher.
Permission failures are explicit synchronization failures, not an empty
catalog. The CRD rejects legacy workload references.

## Operator Configuration (owner-approved 2026-11-30)

Operators need to deploy the chart without patching rendered manifests. All
new values default to empty or enabled-as-before, so default renders keep the
previous Deployment, RBAC, and CRD apart from the CRD keep annotation.

**CRD lifecycle.** `crds.install` (default `true`) renders the
`DigitalFortressSite` CRD as a regular template annotated
`helm.sh/resource-policy: keep`, so Helm still upgrades its schema but
`helm uninstall` leaves the CRD and every site resource in place. With
`crds.install=false` the chart omits the CRD for externally managed
installations; operators must install a matching schema first. A kept CRD is
no longer owned by a release after uninstall; reinstalling over it requires
Helm adoption metadata or `crds.install=false`. Helm's `crds/` directory was
rejected because Helm never upgrades those CRDs.

**Native OIDC.** Nonempty `oidc.nativeClientId`, `oidc.nativeScopes`, and
`oidc.apiAudience` set `Oidc__NativeClientId`, `Oidc__NativeScopes`, and
`Oidc__ApiAudience`. Empty values omit the variables, preserving the
application defaults (no native metadata, `openid groups`,
`digital-fortress-api`).

**Extensibility.** `extraEnv`, `extraVolumes`, and `extraVolumeMounts` are
Kubernetes lists appended verbatim, after chart-managed variables. They cover
`SITE_PATH` catalogs and root catalog metadata without chart-specific values.

**Pod settings.** `podLabels` and `podAnnotations` are added to the pod
template; the chart's `app` selector label always wins a key conflict.
`resources`, `livenessProbe`, `readinessProbe`, and `startupProbe` are passed
through only when set. The chart defines no default probes because production
builds do not map the Aspire `/health` and `/alive` endpoints.
`imagePullSecrets` adds pod pull-secret references for private registries.
`image.pullPolicy` defaults to `IfNotPresent` and remains configurable.

**Scaling and Data Protection.** `replicaCount` defaults to one, and shared
Data Protection storage is enabled by default. When
`dataProtection.existingSecret` is empty, the chart creates a release-named
Secret and retains it on uninstall; it skips rendering that Secret when it
already exists, allowing reinstall without replacing or adopting the key ring.
An external Secret may be selected with `dataProtection.existingSecret`, or
storage may be disabled with `dataProtection.enabled: false`. When chart RBAC
is enabled, a namespaced Role grants the release service account only `get` and
`update` access to the selected Secret. With chart RBAC disabled, operators
provide equivalent permissions. Values greater than one replica require shared
Data Protection storage. Configured storage errors must not fall back to the
temporary-directory key ring. Operators must enable Kubernetes encryption at
rest for the Secret. Multi-replica deployments also require session affinity at
the external ingress or proxy. The chart does not add HPA, PodDisruptionBudget,
or Ingress resources.

For a file-only Helm deployment without a kubeconfig, clearing
`KUBERNETES_SERVICE_HOST` also prevents the Secret client from finding the
in-cluster API. Disable Data Protection Secret storage in that configuration;
the application then uses temporary-directory keys and only one replica.

**RBAC granularity.** `rbac.configMaps` and `rbac.pods` (default `true`)
control the ConfigMap and pod rules; disable them only when no site uses
`contentRef` or `podSelector`, because such sites then fail synchronization
explicitly. A nonempty `rbac.namespaces` list moves enabled ConfigMap and pod
rules from the ClusterRole into a Role and RoleBinding in each listed
namespace. `DigitalFortressSite` list/watch remains cluster-wide, because
discovery spans all namespaces; sites in unlisted namespaces that reference
ConfigMaps or pods fail synchronization explicitly.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Deployment format | Helm chart packages the web deployment and Kubernetes catalog resources. **[inferred]** | Raw manifests or an operator. | The tracked chart templates define this interface. |
| Service exposure | ClusterIP service on port 8081 targeting container port 8080. **[proposed 2026-11-27]** | Override `ASPNETCORE_HTTP_PORTS` to 8081. | The image listens on 8080 by default; targeting it avoids a chart-only port override and matches the Docker example. |
| Forwarded headers | Enabled by default through `ASPNETCORE_FORWARDEDHEADERS_ENABLED`. **[proposed 2026-11-27]** | Configure explicit known proxies in code. | Digital Fortress is expected behind an ingress that terminates TLS. The ASP.NET Core switch trusts forwarded headers from any source, so Digital Fortress must be reachable only through that proxy. |
| Kubernetes permissions | **Owner-approved:** by default, cluster-wide list/watch for DigitalFortressSites, ConfigMaps, and pods, bound to the release's service account. | Restrict catalog discovery to the release namespace. | The web catalog discovers resources in every namespace and maintains live dependency snapshots. |
| Secret handling | OIDC secret is supplied by a pre-existing Kubernetes Secret. **[inferred]** | Store secret material in chart values. | The deployment references secret keys rather than embedding a value. |
| CRD lifecycle | **Owner-approved:** `crds.install` toggle plus `helm.sh/resource-policy: keep`. | Helm `crds/` directory; toggle without keep. | Uninstall must not delete site resources, while upgrades still update the schema. |
| RBAC granularity | **Owner-approved:** per-rule toggles and optional namespaced ConfigMap/pod Roles; site discovery stays cluster-wide. | Fully namespaced discovery. | Narrows dependency reads without reversing cluster-wide discovery or changing the application. |
| Probes | **Owner-approved:** pass-through probe values, unset by default. | Default TCP probes; production health endpoints. | Production builds expose no health endpoint, so operators choose probes for their environment. |
| Default image tag | **Owner-approved:** use chart `appVersion` unless `image.tag` is explicitly overridden. | Default to floating `latest`. | A chart installation resolves to the image version packaged by that chart, while allowing intentional overrides. |
| Kubernetes provider activation | **Owner-approved:** retain environment-based auto-detection; do not add a chart or application toggle. File-only deployments use the documented `KUBERNETES_SERVICE_HOST` override and ensure neither `KUBECONFIG` nor a home kubeconfig enables the provider. | Add an explicit provider toggle. | The existing workaround supports file-only deployments without introducing another activation setting. |
| Plain-manifest release assets | **Owner-approved:** publish no separate versioned CRD or RBAC assets. Keep Helm OCI as the release path and retain source-pinned CRD and externally managed RBAC instructions for plain-manifest deployments. | Publish versioned CRD and RBAC assets with releases. | Avoids a second release packaging contract while preserving the documented non-Helm installation path. |
| Replica count and key storage | **Owner-approved:** expose `replicaCount`, default one, and enable a retained release-named Data Protection Secret by default; allow an opt-out or externally managed Secret. Reject values greater than one when shared storage is disabled. Multi-replica use also requires external SignalR session affinity. Do not add HPA, PDB, or Ingress resources. | Keep one replica only; require a pre-created Secret; add autoscaling and availability resources. | Persistent shared keys support pod restarts and multiple Interactive Server instances; the operator controls ingress and scaling policy. |
| Image pulls | **Owner-approved:** retain private GHCR packages, default `image.pullPolicy: IfNotPresent`, and optional `imagePullSecrets`; do not store registry credentials in chart values. | Publish packages publicly; default to `Always`. | Versioned or digest-pinned images are documented for deployment, and Kubernetes Secrets keep credentials out of chart configuration. |

## Open Questions & Future Decisions

### Deferred

1. Resolved 2026-11-30: expose a configurable replica count (one by default),
   gated on configured shared Data Protection keys for values greater than one.
   The chart does not provide HPA, PDB, or Ingress resources; multi-replica
   operation requires external SignalR session affinity.
2. Resolved: DigitalFortressSite discovery uses list/watch rather than get.
3. The chart's CRD permits an empty app store value while the chart README
   describes a fixed set of values; which contract is intended?
4. Resolved 2026-11-27: the image listens on 8080; the chart now targets it.
5. Resolved 2026-11-30: retain Kubernetes provider environment-based
   auto-detection; do not add a chart or application toggle. File-only
   deployments use the documented environment override and ensure no kubeconfig
   independently enables the provider.
6. Resolved: `DigitalFortressSite` discovery spans all namespaces, with no namespace
   filter; `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` is no longer used.
7. Resolved 2026-11-30: publish no separate versioned CRD or RBAC assets; Helm
   OCI remains the release path, with source-pinned CRD and external RBAC
   instructions for plain-manifest deployments.
8. Resolved 2026-11-30: the chart enables Data Protection key storage by
   default, creates a release-named Secret unless an external Secret is
   selected, and retains generated key data on uninstall. The application
   updates it with resource-version conflict handling; configured storage
   errors must not fall back to local keys.

## References

- HLD: `docs/high-level-design.md` — System Design
- EARS: `docs/intent/kubernetes-deployment/kubernetes-deployment-specs.md`
- Chart definition and values: `chart/Chart.yaml`, `chart/values.yaml`,
  `chart/README.md`
- Templates: `chart/templates/`
- Web container configuration: `DigitalFortress.Web/DigitalFortress.Web.csproj`
- Kubernetes provider contract: `DigitalFortress.Kubernetes/KubernetesDigitalFortressProvider.cs`
- Site provider tests: `DigitalFortress.Kubernetes.Tests/KubernetesDigitalFortressProviderTests.cs`,
  `DigitalFortress.Kubernetes.Tests/KubernetesProviderRegistrationTests.cs`
- Chart release test: `.github/scripts/release-workflow.test.mjs`
