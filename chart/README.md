# Digital Fortress Helm chart

This chart installs the DigitalFortressSite and user profile CRDs plus optional
example resources for Digital Fortress.
For versions, registry access, installing without Helm, file-backed
deployments, and migration, see the [deployment guide](../docs/deployment.md).

## Install

Create a confidential OIDC client with `https://<digital-fortress-host>/signin-oidc` as an allowed redirect URI. The ID token must include the user's Digital Fortress roles in a `groups` claim.

Store the client secret in Kubernetes:

```bash
kubectl create secret generic digital-fortress-oidc --from-literal=client-secret='<secret>' -n default
```

Create a values file:

```yaml
oidc:
  authority: https://identity.example.com/realms/digital-fortress
  clientId: digital-fortress-web
  existingSecret: digital-fortress-oidc
```

The Service listens on port 8081 (`service.port`) and targets container port
8080. The chart sets `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so the OIDC
callback uses `https` behind a TLS-terminating ingress. Set
`forwardedHeaders.enabled=false` only when Digital Fortress is reached without a proxy.

Then install the chart:

```bash
helm install digital-fortress ./chart -n default -f values.production.yaml
```

After the CRD has been installed and registered, enable the example resources:

```bash
helm upgrade digital-fortress ./chart -n default -f values.production.yaml --set exampleResources.enabled=true
```

## DigitalFortressSite resources

The Digital Fortress reads resources across all namespaces. Each resource has a
unique `spec.id` (lowercase letters, digits and hyphens, at most 63 characters)
across the cluster and a nonempty `spec.name`. Duplicate IDs are errors. Other
fields match the site manifest: `description`,
`url`, `icon`, `categories`, `roles`, `usageInstructions`, `isPrivate`,
`isInternal`, and `apps`. Each app has `name`, `scheme`, `store` (one of
`none`, `apple`, `macos`, `google`, `microsoft`, `windows`, or `linux`), and
`storeId`. An empty roles list allows any authenticated user.

```yaml
apiVersion: digitalfortress.swick.app/v1alpha1
kind: DigitalFortressSite
metadata:
  name: home
spec:
  id: home
  name: Home
  url: https://home.example.com
  roles: [admin]
  usageInstructions: |
    Open the home dashboard.
  contentRef:
    name: home-content
    key: logo.png
```

`contentRef` is optional and refers to a ConfigMap in the DigitalFortressSite's namespace. Its
`data` and `binaryData` keys are served at `/<id>/content/<key>` under the
site's role policy. `key` restricts access to one key; omit it to expose all
keys. ConfigMap keys are filenames, not nested paths. Digital Fortress watches
these resources and their referenced ConfigMaps, so changes appear live in open
pages and signed-in native clients. Synchronization, API, permission, and
configuration errors fail the catalog closed (manifest and content `503`)
rather than being silently ignored. If `SITE_PATH` is also configured,
its entries are combined with these resources and win on duplicate site IDs.

With `rbac.create=true` (the default), the chart creates a ClusterRole and
ClusterRoleBinding granting the release's service account `list` and `watch`
on DigitalFortressSites and pods, and `get`, `list`, and `watch` on ConfigMaps across all
namespaces. The watcher only reads referenced ConfigMaps, by name, but the role
lets the service account list and watch every ConfigMap in the cluster. No
Secret access or write verbs are granted. Installing or upgrading requires
permission to manage these cluster-scoped resources. Set `rbac.namespaces` to grant ConfigMap and pod reads only in listed
namespaces; DigitalFortressSite discovery stays cluster-wide, and sites
elsewhere that use `contentRef` or `podSelector` fail the catalog. Set
`rbac.create=false`
only when equivalent permissions are provided externally; update externally
managed RBAC with the `list` and `watch` verbs before upgrading to a watching
release, because missing permissions fail the catalog.
`DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` no longer limits discovery.

## User profile storage

Set a stable, opaque `userProfile.instanceId` to enable Kubernetes-backed
profile storage. The optional `userProfile.namespace` defaults to the Helm
release namespace. Without an instance ID, profile storage remains
unconfigured; the provider does not use in-memory or other ephemeral storage.

With `rbac.create=true`, the chart creates a separate Role and RoleBinding in
the profile namespace, granting only `get`, `create`, `update`, `list`, and
`watch` on `digitalfortressuserprofiles`, and only `get`, `create`, and
`update` on `digitalfortressuserusages` for Most Used counts. It does not add
profile access to the cluster-wide catalog role. If `rbac.create=false`, provide equivalent
namespaced permissions yourself before upgrading. The profile namespace is
independent of `rbac.namespaces`, which controls managed-catalog dependencies.
List/watch access permits reading all profiles in that namespace.

Profiles contain private site URLs and preferences. Before storing production
profiles, configure and verify Kubernetes API-server encryption at rest for
the `digitalfortressuserprofiles` and `digitalfortressuserusages` resources on
Kubernetes 1.26 or later.
Encrypting only Secrets does not protect this custom resource. The application
does not encrypt profile CRs itself. Existing objects must be rewritten after
encryption is enabled and their ciphertext verified in the underlying datastore.
Authorized Kubernetes API readers still receive plaintext, so restrict RBAC.
Back up the custom resources and CRD schemas through the cluster's normal backup
process. With `crds.install=false`, install the `DigitalFortressUserUsage` CRD
from `files/` alongside the profile CRD; deleting it deletes every stored Most
Used count. See the [deployment guide](../docs/deployment.md) for details.

### Pod selectors

Optionally track pods by labels in the DigitalFortressSite's namespace:

```yaml
spec:
  id: home
  name: Home
  url: https://home.example.com
  podSelector:
    matchLabels:
      app.kubernetes.io/name: home
```

`matchLabels` must be a nonempty map of valid Kubernetes labels; all entries
must match a pod. Namespace overrides are rejected; selector expressions are
not supported. A site is available only when at least one matching pod has
phase `Running`, condition `Ready=True`, and no deletion timestamp. Desired
replicas do not determine availability, and pod readiness is not an end-to-end
URL health check. Sites without a selector remain available.

Offline sites remain in the catalog and client manifest (`isAvailable: false`).
Web and native clients show muted cards and an Offline label, disable launches,
and keep guides accessible. **Hide offline apps** defaults off and remembers
the user's browser/device choice. Authorized static content stays accessible.
API errors still fail requests rather than marking every app offline.
Pod changes update open pages and native clients live. Offline sites still participate in
duplicate-ID validation.

Chart RBAC adds cluster-wide core `pods` `list` and `watch`, with no pod get or
write access, and removes the former `apps` workload reads.
With `rbac.create=false`, supply pod list and watch permissions externally.
**Breaking migration:** replace every `workloadRef` with `podSelector.matchLabels`
and upgrade CRD, RBAC, and app together. Legacy references fail explicitly,
including on stored resources, until migrated. Other undeclared selector fields
follow Kubernetes schema pruning; runtime validation rejects unsupported fields.

## Operator values

| Value | Default | Purpose |
|---|---|---|
| `replicaCount` | `1` | Deployment replicas; values greater than one require shared Data Protection storage |
| `dataProtection.enabled` | `true` | Use a shared Kubernetes Secret for the Data Protection key ring; disable for temporary-directory storage |
| `dataProtection.existingSecret` | `""` | Optional externally managed Secret name; otherwise the chart uses a release-named Secret |
| `image.pullPolicy` | `IfNotPresent` | Kubernetes image pull policy; override when required by the registry/tag strategy |
| `crds.install` | `true` | Install and upgrade both CRDs; set `false` when they are managed externally |
| `userProfile.instanceId` | `""` | Stable opaque instance scope; empty leaves profile storage unconfigured |
| `userProfile.namespace` | `""` | Profile storage namespace; empty defaults to the Helm release namespace |
| `oidc.nativeClientId`, `oidc.nativeScopes`, `oidc.apiAudience` | `""` | Native sign-in settings; empty keeps application defaults |
| `extraEnv`, `extraVolumes`, `extraVolumeMounts` | `[]` | Appended verbatim, for example for `SITE_PATH` and root catalog metadata |
| `podLabels`, `podAnnotations` | `{}` | Added to the pod; the `app` selector label cannot be overridden |
| `podSecurityContext` | Restricted-compatible defaults | Pod identity and seccomp settings; override only to match cluster policy |
| `containerSecurityContext` | Read-only, no privilege escalation, no capabilities | Container security settings; override only to match cluster policy |
| `resources` | Requests `100m` CPU/`256Mi`; limits `1` CPU/`512Mi` | Container requests and limits |
| `livenessProbe`, `readinessProbe`, `startupProbe` | HTTP probes on `/alive` and `/health` | Container probes; override for a custom deployment |
| `/tmp` volume | Writable `emptyDir` | Temporary files when the container root filesystem is read-only |
| `imagePullSecrets` | `[]` | Pull secrets for private registries |
| `rbac.configMaps`, `rbac.pods` | `true` | Grant reads for `contentRef` and `podSelector`; disable only when unused |
| `rbac.namespaces` | `[]` | Grant ConfigMap and pod reads only in these namespaces through Roles |

## Scaling and Data Protection keys

Shared Data Protection key storage is enabled by default. The chart creates an
empty Secret with a stable name derived from the release name in the release
namespace, configures the application to use it, and retains it on uninstall
so the key ring survives release removal. During upgrades or reinstall, the
chart skips rendering this Secret if it already exists, preserving app-written
key data.
To use an externally managed Secret instead, set:

```yaml
replicaCount: 2
dataProtection:
  enabled: true
  existingSecret: digital-fortress-data-protection
```

The chart does not create or delete the external Secret. With
`rbac.create=true`, it grants the application service account only `get` and
`update` access to the selected Secret in the release namespace. With
`rbac.create=false`, supply equivalent permissions externally. Enable
Kubernetes Secret encryption at rest and back up the key Secret. Configured
storage failures do not fall back to local keys. Set
`dataProtection.enabled: false` to opt out; this restores temporary-directory
storage and is not compatible with multiple replicas. Upgrading an existing
installation from temporary-directory keys creates a new key ring, so users
may need to sign in again. When shared storage is not configured, the application
continues using temporary-directory keys, including outside Development; these
keys do not survive pod replacement or synchronize between replicas.

For a file-only catalog, clearing `KUBERNETES_SERVICE_HOST` and removing
kubeconfig sources also disables the Secret client's cluster configuration.
Set `dataProtection.enabled: false` in that case; keys are temporary, only one
replica is supported, and pod replacement can require users to sign in again.
See the [file-backed deployment guide](../docs/deployment.md#file-backed-deployment-in-kubernetes).

Multiple replicas also require session affinity at the external ingress or
proxy for SignalR. The chart does not provide Ingress, HPA, or
PodDisruptionBudget resources. Keep one replica unless the ingress is configured
for affinity and shared key storage is available.

By default, startup and liveness probes use HTTP GET `/alive`, and readiness
uses HTTP GET `/health` on port 8080. Both endpoints return status only. Probe
values can be overridden; for example, use TCP probes and serve a root catalog
manifest:

```yaml
readinessProbe:
  tcpSocket:
    port: 8080
extraEnv:
  - name: SITE_PATH
    value: /sites
extraVolumes:
  - name: sites
    configMap:
      name: digital-fortress-root
      items:
        - { key: root.json, path: manifest.json }
extraVolumeMounts:
  - { name: sites, mountPath: /sites, readOnly: true }
```

## CRD lifecycle

The chart installs and upgrades both CRDs, annotated
`helm.sh/resource-policy: keep`, so `helm uninstall` leaves the CRDs and their
resources in place. Deleting the DigitalFortressSite CRD removes every site;
deleting the profile CRD removes every stored profile. Set `crds.install=false`
to manage the CRDs outside this release, including when reinstalling over
kept CRDs. The chart does not silently adopt or recreate externally managed
CRDs. See the [deployment guide](../docs/deployment.md) for profile encryption
and backup requirements.

## OCI packaging

GitHub Actions publishes the chart at `oci://ghcr.io/twsouthwick/charts/digital-fortress`
on pushes to `main` and stable `vMAJOR.MINOR.PATCH` tags. The chart version
and `appVersion` use MinVer. Main builds publish the MinVer prerelease image
tag plus the mutable `dev` tag; stable tags publish the exact version,
`MAJOR.MINOR`, `MAJOR`, and `latest` image tags. Main builds never move stable
image aliases. When `image.tag` is not overridden, the chart uses its
`appVersion`, so the chart and image remain aligned.

Authenticate Helm to GHCR to install a private chart:

```bash
helm install digital-fortress oci://ghcr.io/twsouthwick/charts/digital-fortress --version <version> -n default -f values.production.yaml
```

For a private image, create a registry pull secret and list it in
`imagePullSecrets`. Override `image.repository`
and `image.tag` when using a fork or a specific image version.

To package and publish a chart manually:

```bash
helm package ./chart
helm push digital-fortress-0.1.0.tgz oci://<registry>/charts
```
