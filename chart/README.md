# Digital Fortress Helm chart

This chart installs the DigitalFortressSite CRD and optional example resources for the Digital Fortress.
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
permission to manage these cluster-scoped resources. Set `rbac.create=false`
only when equivalent permissions are provided externally; update externally
managed RBAC with the `list` and `watch` verbs before upgrading to a watching
release, because missing permissions fail the catalog.
`DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` no longer limits discovery.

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

## CRD lifecycle

The CRD is managed by this Helm release. Uninstalling the release removes the
CRD and every DigitalFortressSite resource in every namespace. The chart has no values
for `SITE_PATH`, probes, or disabling the Kubernetes provider, and it cannot
skip the CRD; see the [deployment guide](../docs/deployment.md).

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

For a private image, configure registry pull credentials for the Kubernetes
service account or namespace before installing. Override `image.repository`
and `image.tag` when using a fork or a specific image version.

To package and publish a chart manually:

```bash
helm package ./chart
helm push digital-fortress-0.1.0.tgz oci://<registry>/charts
```
