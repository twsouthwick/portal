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

## User Profile Resource (proposed for issue #93)

The initial durable profile provider uses a separate namespaced
`DigitalFortressUserProfile` custom resource in the existing
`digitalfortress.swick.app/v1alpha1` API group. It stores one versioned,
account-private profile plus its opaque generation and migration-completion
state. The profile's Kubernetes name is derived from the server-controlled
instance ID and validated issuer-plus-subject without exposing raw identity
values. Migration state is a JSON object limited to 64 KiB of serialized UTF-8;
the complete serialized resource submitted to Kubernetes is limited to 1 MiB.
Both limits are checked before a create or update. The configured instance ID
is stable across restarts and host-name changes. Changing it intentionally
selects a different profile namespace of identities; existing resources remain
in place and are not migrated or joined by email.

The chart-managed profile CRD follows the current `crds.install` lifecycle:
it is kept on Helm uninstall, can be omitted for an externally managed CRD,
and must not be silently adopted or recreated when external management is
selected. A profile namespace value defaults to the Helm release namespace;
operators may select a dedicated namespace. Profile API access is granted by
a namespaced Role and RoleBinding separate from the catalog ClusterRole. The
provider requires `get`, `create`, and `update` for profile operations and
`list` and `watch` for the #129 account-scoped invalidation monitor. All five
verbs are limited to the configured profile namespace, independently of
managed-catalog dependency namespaces. The chart grants no cluster-wide
profile access, broad Secret access, or additional profile write verbs.
`rbac.create=false` omits this Role and RoleBinding; external RBAC must grant
the equivalent namespaced permissions.

Each server process starts one namespaced profile watcher only when profile
storage is configured. A complete paginated list establishes its cursor;
watch events advance the cursor and route generic invalidations by the opaque
resource name. A normal watch timeout resumes from the last cursor, while
resource-version expiry or a failed watch causes a relist. Until initial
synchronization or during a failure, subscriptions report notification
unavailability; recovery requires subscribers to re-read their own profiles.
The watcher does not change managed-catalog availability or bypass the
profile CRD encryption-at-rest prerequisite.

The chart exposes a stable opaque `userProfile.instanceId` and optional
`userProfile.namespace`; the application receives the instance ID and
namespace through explicit configuration. An unset instance ID leaves profile
storage unconfigured, so customization reports unavailable and profile API
operations return `503` without an ephemeral fallback. The proposed default
namespace is the Helm release namespace. With `crds.install=false` or
`rbac.create=false`, operators must supply the matching namespaced CRD or
permissions themselves. Changing the instance ID selects a new profile scope;
the old profiles are retained and are not silently migrated. The initial
feature includes no instance-ID migration operation; operators must restore
the original configured ID to return to its existing profiles.

Profiles contain personal URLs and preferences. Operators must explicitly
configure and verify Kubernetes API-server encryption at rest for the
`digitalfortressuserprofiles` resource; enabling encryption only for Secrets
is insufficient. The application does not implement its own encryption keys
for this resource. This requires Kubernetes 1.26 or later for custom-resource
encryption. The operator documentation must explain CRD upgrades,
externally managed installation, RBAC, backups and retention, encryption
verification, and that deliberate CRD deletion deletes all stored profiles.
If profile storage is unconfigured or unavailable, the profile provider
reports unavailable and the API returns `503`; it does not switch to memory
or other ephemeral storage and claim a write succeeded.

## User Usage Resource (approved under owner delegation; issue #126)

Most Used counts are stored in a separate namespaced
`DigitalFortressUserUsage` custom resource (plural
`digitalfortressuserusages`) in the `digitalfortress.swick.app/v1alpha1` API
group and the configured profile namespace. Its name is `usage-` followed by
the same opaque instance-and-identity hash as the profile resource, and its
spec stores that instance ID and identity hash with the bounded counts
and operation IDs. The chart installs its CRD alongside the
profile CRD under the same `crds.install` lifecycle.

The usage store uses only `get`, `create`, and `update`; the namespaced profile
Role grants those verbs on `digitalfortressuserusages` and no `list`, `watch`,
or `delete`. No watcher observes usage resources, so launch batches never
produce profile invalidations. `rbac.create=false` and `crds.install=false`
require operators to supply the equivalent CRD and permissions. Usage storage
is configured exactly when profile storage is configured.

Usage counts reveal which sites an account uses. Operators who require
encryption at rest for profiles must also include `digitalfortressuserusages`
in the API server encryption configuration. Deleting the usage CRD deletes all
stored counts.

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

## Proposed Production Pod Defaults (for owner review 2026-12-08)

The chart's rendered Deployment uses defaults compatible with the Kubernetes
Restricted Pod Security Standard: run as non-root UID/GID 1654, use the
RuntimeDefault seccomp profile, disallow privilege escalation, drop all
capabilities, and make the container root filesystem read-only. A writable
`emptyDir` mounted at `/tmp` supports the application's temporary Data
Protection key fallback and other temporary files; the pod filesystem group
allows the non-root process to use that volume. Operators may override the pod
and container security contexts and resource settings.

Default resource requests are 100m CPU and 256Mi memory; limits are 1 CPU and
512Mi memory. The chart configures HTTP probes against container port 8080:
`/health` for readiness and `/alive` for both startup and liveness. Probe
values remain overridable. These endpoints return status only and are
anonymous, as specified by the runtime-services design.

The Data Protection Secret remains enabled by default and retained on
uninstall. If disabled, the application retains its temporary-directory
fallback; such keys are not durable across restarts or shared across replicas.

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
| Probes | **Owner-approved (2026-12-08):** default HTTP readiness, startup, and liveness probes use `/health` and `/alive` on port 8080; operators may override them. | TCP probes; no default probes. | Production health endpoints expose only status, without individual check details, and allow the chart to detect readiness and liveness. |
| Restricted pod defaults | **Proposed:** non-root UID/GID 1654, RuntimeDefault seccomp, no privilege escalation, no capabilities, read-only root filesystem, and a writable `/tmp` volume. | Leave security settings to the operator. | The default chart installation should satisfy Restricted Pod Security while preserving app temporary-file needs. |
| Resource defaults | **Proposed:** requests 100m CPU/256Mi memory and limits 1 CPU/512Mi memory, all overridable. | No defaults; operator-supplied values only. | Provide a modest baseline for clusters enforcing resource quotas. |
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
9. Proposed 2026-12-08: production chart defaults use restricted pod settings,
   resource requests/limits, and HTTP probes. Temporary Data Protection key
   storage remains available when shared storage is explicitly disabled.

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
