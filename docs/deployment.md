# Deploying Digital Fortress

This guide is for operators running Digital Fortress on Kubernetes, especially when
starting with a file-backed catalog and later moving to `DigitalFortressSite`
resources. It describes the current behavior. Limitations are marked as
**Not supported**. The [Helm chart](../chart/README.md) is optional; every
step below can be done with plain manifests or Kustomize.

Match this guide to the source commit used to build your image and chart.
Earlier versions discover only one Kubernetes namespace and have different
chart port settings; select a published build containing the cross-namespace
and chart fixes before relying on the behavior described here.

## Versions and installation

### Published artifacts

| Artifact | Location | Published by |
|---|---|---|
| Container image (linux/amd64, linux/arm64) | `ghcr.io/twsouthwick/digital-fortress` | `build.yaml` on pushes to `main` and `v*` tags |
| Helm chart | `oci://ghcr.io/twsouthwick/charts/digital-fortress` | Same job; chart `version` and `appVersion` equal the image version |
| Native client builds | GitHub release `dev` | Not needed for the web deployment |

Versions come from [MinVer](https://github.com/adamralph/minver) with the tag
prefix `v`:

- A stable tag `vX.Y.Z` publishes the image tags `X.Y.Z`, `X.Y`, `X`, and
  `latest`, plus chart `X.Y.Z`.
- A push to `main` publishes image tag `<prerelease>` and the mutable `dev`
  tag, plus chart `<prerelease>`. Until the first stable tag exists, the
  prerelease is `0.0.0-alpha.0.<height>`, where `<height>` is
  `git rev-list --count <commit>` minus 1.

There is currently no stable tag, so `latest` does not exist. Use the newest
main build.

### Finding the newest build and its commit

The newest successful main build is the newest successful `build.yaml` push
run on `main`:

```bash
gh run list -R twsouthwick/portal --workflow build.yaml --branch main \
  --event push --status success -L 1 --json headSha,databaseId
```

The `dev` GitHub release is updated by the same push and names both values.
Its title is the version, and its body starts with
`Development build for commit <sha>`:

```bash
gh release view dev -R twsouthwick/portal --json name,body \
  --jq '.name, (.body | capture("commit (?<sha>[0-9a-f]{40})").sha)'
```

You can also compute the version for any commit: in a full clone, the version
is `0.0.0-alpha.0.$(( $(git rev-list --count <sha>) - 1 ))`. The run log for
the "Publish container" step prints `Pushed image index
'twsouthwick/digital-fortress:<version>, dev'`.

Images carry the `org.opencontainers.image.version` label but **no** revision
or source label. To confirm what an image is, compare its version label with
the release, or the exact tag's digest with the run log:

```bash
skopeo inspect --creds "<user>:<token>" docker://ghcr.io/twsouthwick/digital-fortress:dev \
  | jq '.Labels["org.opencontainers.image.version"], .Digest'
```

Pin deployments to the exact version tag (or the digest), not `dev`. Helm
needs the exact prerelease version (or `--devel`):

```bash
helm show chart oci://ghcr.io/twsouthwick/charts/digital-fortress --version '<exact-version>'
```

### Registry visibility and pull credentials

The source repository is public, but the GHCR image and chart packages are
**private**: anonymous pulls return `unauthorized`. To pull them:

1. Create a GitHub token with `read:packages` for an account that can read
   the packages.
2. Log in for Helm or skopeo: `helm registry login ghcr.io -u <user>` or
   `skopeo login ghcr.io`.
3. Give Kubernetes a pull secret and reference it from the pod's service
   account or pod spec:

   ```bash
   kubectl -n digital-fortress create secret docker-registry ghcr-pull \
     --docker-server=ghcr.io --docker-username=<user> --docker-password=<token>
   ```

With the chart, reference the secret in `imagePullSecrets`:

```yaml
imagePullSecrets:
  - name: ghcr-pull
```

The package owner can also make the packages public in the GitHub package
settings, which removes the need for credentials.

## Data Protection keys and scaling

The chart defaults to one replica and enables shared Data Protection storage.
It creates an empty Secret with a stable name derived from the release name in
the release namespace and retains it on Helm uninstall. On upgrades or reinstall,
it skips rendering the Secret if it already exists, preserving key data written
by the application. To use an externally managed Secret instead:

```yaml
replicaCount: 2
dataProtection:
  enabled: true
  existingSecret: digital-fortress-data-protection
```

With `rbac.create=true`, the chart grants the application service account only
`get` and `update` access to the selected Secret in the release namespace. When
chart RBAC is disabled, configure equivalent namespaced permissions. Enable
Kubernetes Secret encryption at rest and back up the key Secret. If configured
storage is missing or unavailable, the application reports the failure instead
of reverting to local keys. Set `dataProtection.enabled: false` to opt out and
use temporary-directory storage; this is not compatible with multiple
replicas. Upgrading from an existing temporary-directory key ring creates a
new shared ring, so users may need to sign in again.
The default image pull policy is `IfNotPresent`; private GHCR images require a
Kubernetes pull Secret referenced with `imagePullSecrets`.

Multiple replicas also require session affinity at the external ingress or
proxy because Blazor Interactive Server uses SignalR. Shared Data Protection
keys do not distribute in-memory circuits. The chart does not provide an
Ingress, HPA, or PodDisruptionBudget; keep one replica unless the ingress is
configured for affinity and the shared key Secret is available. See
[Microsoft's SignalR scaling guidance](https://learn.microsoft.com/en-us/aspnet/core/signalr/scale?view=aspnetcore-10.0).

### CRD and RBAC without Helm

No plain-manifest or Kustomize release assets are published. The CRD in the
chart is plain YAML with no templating, so you can apply it from a
commit-pinned raw URL. Use the commit that matches your image version (see
above):

```text
https://raw.githubusercontent.com/twsouthwick/portal/<sha>/chart/files/digitalfortresssites.digitalfortress.swick.app.yaml
```

The RBAC exists only as Helm templates. This is equivalent cluster-wide RBAC
for a Digital Fortress running in namespace `digital-fortress` as service account `digital-fortress`.
The catalog watcher needs `list` and `watch` in addition to `get`; when
upgrading externally managed RBAC from an earlier release, add these verbs
before deploying the new image. It needs no Secret access or write verbs.
Creating the ClusterRole and ClusterRoleBinding requires cluster-scoped
permissions:

```yaml
# rbac.yaml
apiVersion: v1
kind: ServiceAccount
metadata:
  name: digital-fortress
imagePullSecrets:
  - name: ghcr-pull
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata:
  name: digital-fortress-reader
rules:
  - apiGroups: ["digitalfortress.swick.app"]
    resources: ["digitalfortresssites"]
    verbs: ["list", "watch"]
  - apiGroups: [""]
    resources: ["configmaps"]
    verbs: ["get", "list", "watch"]
  - apiGroups: [""]
    resources: ["pods"]
    verbs: ["list", "watch"]
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRoleBinding
metadata:
  name: digital-fortress-reader
roleRef:
  apiGroup: rbac.authorization.k8s.io
  kind: ClusterRole
  name: digital-fortress-reader
subjects:
  - kind: ServiceAccount
    name: digital-fortress
    namespace: digital-fortress
```

For plain manifests, apply the pinned CRD and RBAC, then wait for the CRD to
be established:

```bash
kubectl apply -f 'https://raw.githubusercontent.com/twsouthwick/portal/<sha>/chart/files/digitalfortresssites.digitalfortress.swick.app.yaml'
kubectl wait --for=condition=Established --timeout=60s crd/digitalfortresssites.digitalfortress.swick.app
kubectl -n digital-fortress apply -f rbac.yaml
```

Replace `<sha>` with the matching commit and create the `digital-fortress` namespace
first if needed.

Kustomize can reference the pinned CRD URL directly:

```yaml
# kustomization.yaml
apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
namespace: digital-fortress
resources:
  - https://raw.githubusercontent.com/twsouthwick/portal/<sha>/chart/files/digitalfortresssites.digitalfortress.swick.app.yaml
  - rbac.yaml
  - deployment.yaml
```

To upgrade the CRD, change `<sha>` and apply it again. The CRD has one served
and stored version, `v1alpha1`. The `namespace:` setting does not affect it,
because CRDs are cluster-scoped.

With Helm, set `rbac.namespaces` to the namespaces containing referenced
ConfigMaps and selected pods; the chart then grants those reads through a Role
and RoleBinding per namespace and keeps only DigitalFortressSite discovery in
its ClusterRole. Set `rbac.configMaps=false` or `rbac.pods=false` when no site
uses `contentRef` or `podSelector`.

By default, the chart's ClusterRole grants `get`, `list`, and `watch` on **all** ConfigMaps
cluster-wide. The watcher reads referenced ConfigMaps with namespaced,
name-filtered requests, so namespace Roles are sufficient. To
limit that access, remove its ConfigMap rule and instead apply this Role and
RoleBinding in each namespace containing referenced ConfigMaps, changing
`media` as needed:

```yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata:
  name: digital-fortress-configmap-reader
  namespace: media
rules:
  - apiGroups: [""]
    resources: ["configmaps"]
    verbs: ["get", "list", "watch"]
---
apiVersion: rbac.authorization.k8s.io/v1
kind: RoleBinding
metadata:
  name: digital-fortress-configmap-reader
  namespace: media
roleRef:
  apiGroup: rbac.authorization.k8s.io
  kind: Role
  name: digital-fortress-configmap-reader
subjects:
  - kind: ServiceAccount
    name: digital-fortress
    namespace: digital-fortress
```

Keep the cluster-wide DigitalFortressSite `list` and `watch` permissions:
namespace Roles alone cannot authorize the cluster-wide requests. Digital
Fortress still discovers DigitalFortressSites in every namespace; if one
references a ConfigMap without an appropriate `get`, `list`, and `watch` grant,
the catalog fails. Optionally restrict each Role to
specific ConfigMap names with `resourceNames`.

### CRD lifecycle and deletion

- With `crds.install=true` (the default), the chart installs the CRD from
  `files/` as a regular template, not through Helm's `crds/` directory, so
  Helm creates and upgrades it with the release. The CRD carries
  `helm.sh/resource-policy: keep`, so `helm uninstall` leaves the CRD and
  every `DigitalFortressSite` in place. Releases before this annotation delete
  the CRD on uninstall; upgrade before uninstalling.
- After uninstall the kept CRD is no longer owned by a release. Reinstall with
  `crds.install=false`, or delete the CRD (and every site) first.
- Deleting the CRD by any means, such as `kubectl delete` or a GitOps prune
  after removing it from a Kustomization, removes **every
  `DigitalFortressSite` in every namespace**. Protect it from pruning, for example with
  `kustomize.toolkit.fluxcd.io/prune: disabled` (Flux) or
  `argocd.argoproj.io/sync-options: Prune=false,Delete=false` (Argo CD).
- To manage the CRD outside the chart, apply it separately and set
  `crds.install=false`. Helm refuses to adopt an existing CRD that it does not
  own.
- ConfigMaps referenced by `contentRef` are ordinary resources and are not
  deleted with the CRD.

The chart also installs and retains the namespaced
`DigitalFortressUserProfile` CRD and the namespaced `DigitalFortressUserUsage`
CRD that stores Most Used counts. Deleting the profile CRD deletes every stored
profile, and deleting the usage CRD deletes every stored Most Used count; back
up the resources and schemas before any deliberate CRD removal. All three CRDs
follow `crds.install`, so set it to `false` only when all are installed and
upgraded externally.

### User profile storage

The initial profile provider stores account data in namespaced
`DigitalFortressUserProfile` resources through the Kubernetes API. Configure a
stable opaque instance ID to enable it:

```yaml
userProfile:
  instanceId: production-digital-fortress
  # Optional; defaults to the Helm release namespace.
  namespace: digital-fortress-profiles
```

The chart passes these values as `UserProfile__InstanceId` and
`UserProfile__Namespace`. Changing the instance ID selects a new identity
scope; existing resources remain in place and are not joined or migrated.
When the instance ID is absent, profile storage is unconfigured and the
provider has no in-memory fallback. If the namespace is explicitly set, the
service account needs permissions there.

For local development, use a Kubernetes context available through the normal
`KUBECONFIG`/default kubeconfig, install the profile CRD, and configure the
same `UserProfile:InstanceId` and `UserProfile:Namespace` values. Leave the
instance ID unset to run without profile storage; profile API calls then
return `503` while catalog and sign-in behavior remain independent.

With `rbac.create=true`, the chart creates a separate namespaced Role and
RoleBinding limited to `get`, `create`, `update`, `list`, and `watch` on
`digitalfortressuserprofiles`, plus only `get`, `create`, and `update` on
`digitalfortressuserusages` for per-account Most Used counts. Usage resources
are never listed or watched. It does not grant profile access through the
cluster-wide catalog role. With `rbac.create=false`, supply equivalent
permissions in the selected profile namespace, independently of the
`rbac.namespaces` used for managed-catalog dependencies. For example, replace
the namespace and service-account values below with those for your deployment:

```yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata:
  name: digital-fortress-user-profiles
  namespace: digital-fortress-profiles
rules:
  - apiGroups: ["digitalfortress.swick.app"]
    resources: ["digitalfortressuserprofiles"]
    verbs: ["get", "create", "update", "list", "watch"]
  - apiGroups: ["digitalfortress.swick.app"]
    resources: ["digitalfortressuserusages"]
    verbs: ["get", "create", "update"]
---
apiVersion: rbac.authorization.k8s.io/v1
kind: RoleBinding
metadata:
  name: digital-fortress-user-profiles
  namespace: digital-fortress-profiles
roleRef:
  apiGroup: rbac.authorization.k8s.io
  kind: Role
  name: digital-fortress-user-profiles
subjects:
  - kind: ServiceAccount
    name: digital-fortress-digital-fortress
    namespace: digital-fortress
```

List/watch permission allows the application to read every profile in that
namespace. Monitor permission or connectivity failures make profile change
notifications unavailable; the managed catalog remains independent.
`crds.install=false` also requires the profile and usage CRDs to be managed
externally.

Each signed-in account's Most Used counts are stored in a
`DigitalFortressUserUsage` resource named `usage-<identity hash>` in the
profile namespace. Without that CRD or permission, launches still work but
Most Used counts are reported as unavailable.

Profiles contain personal URLs and preferences. Before using profile storage
in production, configure and verify Kubernetes API-server encryption at rest
for the `digitalfortressuserprofiles` and `digitalfortressuserusages`
resources on Kubernetes 1.26 or later. Usage records reveal which sites an
account launches. Encrypting only Secrets does not protect custom resources, and Digital
Fortress does not apply application-managed encryption to these records.
Follow the [Kubernetes encryption-at-rest guidance](https://kubernetes.io/docs/tasks/administer-cluster/encrypt-data/)
and verify that the API-server encryption configuration covers this resource.
Existing objects remain in their previous storage format until rewritten after
encryption is enabled. Follow the Kubernetes guidance to rewrite existing
profiles and verify the resulting ciphertext in the underlying datastore;
configuration alone does not prove that existing objects are encrypted.
Authorized Kubernetes API readers receive plaintext even when encryption at
rest is enabled, so restrict profile API access using Kubernetes RBAC.
Back up profiles with the cluster's normal backup process and
protect the CRD from pruning. Uninstalling the Helm release keeps the CRD;
explicitly deleting it removes all profiles.

## File-backed deployment in Kubernetes

### The Kubernetes provider turns itself on in pods

Digital Fortress reads `DigitalFortressSite` resources whenever **any** of these is true. There
is no configuration switch:

- `KUBERNETES_SERVICE_HOST` is non-empty. Kubelet sets it in every pod.
- `KUBECONFIG` is set.
- `~/.kube/config` exists.

In a pod it uses the mounted service-account token. To run file-only, override
the variable with an empty value. Container `env` entries take precedence over
the variables that kubelet injects. Also ensure `KUBECONFIG` is unset or empty
and the container has no default `~/.kube/config`; either would still enable
the provider:

```yaml
env:
  - name: KUBERNETES_SERVICE_HOST
    value: ""
```

With Helm, use the following values along with the site mounts and `SITE_PATH`:

```yaml
dataProtection:
  enabled: false
extraEnv:
  - name: KUBERNETES_SERVICE_HOST
    value: ""
```

Clearing the host and kubeconfig sources prevents the default Secret-backed key
store from connecting. Disabling it uses temporary-directory keys, which do not
survive pod replacement, and requires a single replica. Users may need to sign
in again after replacement.

You can also set `automountServiceAccountToken: false`, but only together with
the override and, for Helm, disabled Data Protection Secret storage. Otherwise
the provider or key store fails because the token is missing.

### Failure behavior when `SITE_PATH` is set

File providers are created on the first catalog or content request, and the
Kubernetes watcher synchronizes in the background, so startup succeeds even
when the catalog sources are broken. Requests then behave as follows:

| Condition | Startup | Site list (UI) and `/api/manifest` | `/<id>/content/...` |
|---|---|---|---|
| `SITE_PATH` missing or not a directory/`.zip` | OK | Fails on every request (UI error, manifest `503`) | Fails |
| Malformed `manifest.json`, such as an invalid `store` | OK | Fails on every request until restart | Fails |
| Kubernetes provider active, CRD missing (`404`) | OK | **Fails**, including file-backed sites | File sites work; other IDs return `503` |
| Kubernetes provider active, RBAC missing (`403`) | OK | **Fails**, including file-backed sites | File sites work; other IDs return `503` |
| Kubernetes watcher still synchronizing or lost synchronization | OK | **Fails** until synchronized; recovers automatically | As above |
| Invalid or duplicate `DigitalFortressSite`, missing ConfigMap or key | OK | **Fails** | As above |

A Kubernetes error fails the whole catalog because the catalog combines every
provider and never serves a stale Kubernetes snapshot. For a file-only phase, **disable the Kubernetes provider** as
shown above. Before you enable it, install the CRD and RBAC.

Startup does fail without `Oidc:Authority`, `Oidc:ClientId`, and
`Oidc:ClientSecret`.

### Required settings

The chart maps `oidc.apiAudience`, `oidc.nativeClientId`, and
`oidc.nativeScopes` to the matching `Oidc__` variables; set other variables
with `extraEnv`.

| Setting | Required | Notes |
|---|---|---|
| `Oidc__Authority` | Yes | Issuer URL, such as `https://auth.example.com` |
| `Oidc__ClientId` | Yes | OIDC client ID, such as `digital-fortress` |
| `Oidc__ClientSecret` | Yes | Plain-text client secret; load it from a Secret |
| `Oidc__RequireHttpsMetadata` | No | Default `true`; keep it `true` in production |
| `Oidc__ApiAudience` | No | Default `digital-fortress-api`; see [Audiences](#audiences) |
| `Oidc__NativeClientId` | No | Public client ID; without it native OIDC metadata is unavailable |
| `Oidc__NativeScopes` | No | Whitespace-separated native scopes; defaults to `openid groups` when unset or blank |
| `SITE_PATH` | For file catalogs | A directory, or a `.zip` file whose root contains `manifest.json` |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | Behind a TLS proxy | `true`; see [Reverse proxy](#reverse-proxy-and-tls) |
| `KUBERNETES_SERVICE_HOST` | File-only phase | `""` disables in-cluster detection when no kubeconfig exists |
| `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` | No | Legacy setting is ignored; discovery is cluster-wide |

The image runs as UID 1654 from `/app` and listens on **port 8080**
(`ASPNETCORE_HTTP_PORTS`). The `SITE_PATH` files must be readable by that UID.
No write access is needed except under `/tmp`. Data-protection keys, which
sign the login cookie, are stored in `/tmp/swick.digital-fortress.web/keys`, so:

- With `readOnlyRootFilesystem: true`, mount an `emptyDir` at `/tmp`.
- The keys are ephemeral. After a restart users must sign in again, and
  running more than one replica breaks sign-in. Run **one replica**.

Mount options for `SITE_PATH`:

- **ZIP in a ConfigMap or Secret**: create an archive of the site directory
  with `manifest.json` at its root. Store it as `binaryData` (limit 1 MiB) and
  set `SITE_PATH=/sites/sites.zip`.
- **Directory from a ConfigMap**: ConfigMap keys cannot contain `/`, so map
  each key to a nested path with `items`, as in the example below.
- **Directory on a volume** (PVC, NFS, or hostPath): set `SITE_PATH` to the
  mounted directory.

### When file changes take effect

- `manifest.json` files and `usage.md` are read **once**, on the first catalog
  request after startup. To apply changes, **restart the pod** (for example
  with `kubectl rollout restart`).
- A ZIP is opened once. Restart after you replace it.
- Files under a directory source's `content/` folder are read from disk on
  each request, so additions and edits are served without a restart.
- Kubelet updates mounted ConfigMaps after a delay, but not when they are
  mounted with `subPath`. Digital Fortress still needs a restart to re-read manifests.

### Example file-only deployment

Replace `<exact-version>` with a published version matching the intended
source commit.

```yaml
apiVersion: v1
kind: ConfigMap
metadata:
  name: digital-fortress-sites
data:
  root.json: |
    { "name": "Homelab", "description": "Applications on the home network" }
  jellyfin.json: |
    { "id": "jellyfin", "name": "Jellyfin", "url": "https://jellyfin.example.com",
      "icon": "bi bi-film", "roles": ["media"] }
  jellyfin.md: |
    Sign in with your homelab account.
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: digital-fortress
spec:
  replicas: 1
  selector:
    matchLabels: { app: digital-fortress }
  template:
    metadata:
      labels: { app: digital-fortress }
    spec:
      serviceAccountName: digital-fortress
      automountServiceAccountToken: false
      containers:
        - name: digital-fortress
          image: ghcr.io/twsouthwick/digital-fortress:<exact-version>
          ports:
            - name: http
              containerPort: 8080
          env:
            - name: KUBERNETES_SERVICE_HOST
              value: ""
            - name: SITE_PATH
              value: /sites
            - name: ASPNETCORE_FORWARDEDHEADERS_ENABLED
              value: "true"
            - name: Oidc__Authority
              value: https://auth.example.com
            - name: Oidc__ClientId
              value: digital-fortress
            - name: Oidc__ClientSecret
              valueFrom:
                secretKeyRef: { name: digital-fortress-oidc, key: client-secret }
          readinessProbe:
            httpGet: { path: /favicon.png, port: http }
          livenessProbe:
            tcpSocket: { port: http }
          securityContext:
            readOnlyRootFilesystem: true
            allowPrivilegeEscalation: false
          volumeMounts:
            - { name: sites, mountPath: /sites, readOnly: true }
            - { name: tmp, mountPath: /tmp }
      volumes:
        - name: sites
          configMap:
            name: digital-fortress-sites
            items:
              - { key: root.json, path: manifest.json }
              - { key: jellyfin.json, path: jellyfin/manifest.json }
              - { key: jellyfin.md, path: jellyfin/usage.md }
        - name: tmp
          emptyDir: {}
---
apiVersion: v1
kind: Service
metadata:
  name: digital-fortress
spec:
  selector: { app: digital-fortress }
  ports:
    - name: http
      port: 80
      targetPort: http
```

With the chart, mount the same files with `extraVolumes`,
`extraVolumeMounts`, and `extraEnv` (for example `SITE_PATH`, or
`KUBERNETES_SERVICE_HOST: ""` for file-only catalogs). For file-only catalogs
without kubeconfig sources, also set `dataProtection.enabled: false` as
described above. The chart defaults to HTTP startup and liveness probes against
`/alive` and a readiness probe against `/health` on container port 8080.
Override `livenessProbe`, `readinessProbe`, or `startupProbe` when the deployment
uses a different probe mechanism.

The chart defaults to a non-root UID/GID 1654, RuntimeDefault seccomp, no
privilege escalation or Linux capabilities, and a read-only container root
filesystem. A writable `emptyDir` at `/tmp` supports temporary files. Default
resource requests are 100m CPU and 256Mi memory; limits are 1 CPU and 512Mi.
Override `podSecurityContext`, `containerSecurityContext`, or `resources` when
cluster policy or observed workload needs require different values.

## Authentication and networking

### Authelia OIDC client

Digital Fortress uses the authorization code flow with PKCE, a form-post response, and
`client_secret_post` client authentication. It requests the scopes `openid`,
`profile`, and `groups`. It reads the display name from the `name` claim and
roles from the `groups` claim of the **ID token**. Digital Fortress does not call the
userinfo endpoint, so those claims must be in the ID token. Authelia 4.39 or
later supports this through a claims policy. By default, the `groups` scope
makes the groups claim available from UserInfo; the claims policy's `id_token`
list also places it in the ID token for Digital Fortress's web sign-in. Its
`access_token` list places groups in JWT access tokens for the native client
(see [Native Authelia client](#native-authelia-client)); it requires Authelia
4.39.16 or later and has no effect on the web client's opaque access tokens.

```yaml
identity_providers:
  oidc:
    claims_policies:
      digital-fortress:
        id_token: ['groups', 'name']
        access_token: ['groups']
    clients:
      - client_id: 'digital-fortress'
        client_name: 'Digital Fortress'
        # authelia crypto hash generate pbkdf2 --variant sha512 --random --random.length 72 --random.charset rfc3986
        client_secret: '$pbkdf2-sha512$...'
        public: false
        claims_policy: 'digital-fortress'
        authorization_policy: 'one_factor'
        consent_mode: 'implicit'    # optional: skip the consent screen
        require_pkce: true
        pkce_challenge_method: 'S256'
        redirect_uris:
          - 'https://digital-fortress.example.com/signin-oidc'
        scopes: ['openid', 'profile', 'groups']
        response_types: ['code']
        response_modes: ['form_post']
        grant_types: ['authorization_code']
        token_endpoint_auth_method: 'client_secret_post'
```

- **Callback URI:** `https://<digital-fortress-host>/signin-oidc`, which must match
  exactly. Digital Fortress builds it from the request's scheme and host, so a
  TLS-terminating proxy must forward `X-Forwarded-Proto` and Digital Fortress must
  trust it (see below). Otherwise Authelia rejects an `http://` redirect URI.
- **Client secret:** Authelia stores the hash. Put the plain-text value in a
  Kubernetes Secret used as `Oidc__ClientSecret`:
  `kubectl -n digital-fortress create secret generic digital-fortress-oidc --from-literal=client-secret='<plain secret>'`.
- **Groups:** each Authelia group name becomes a Digital Fortress role. A site's `roles`
  are matched against those names. A site with no roles is visible to any
  authenticated user. Grant the `groups` scope. Authelia returns the groups
  from UserInfo by default; the claims policy above is needed because Digital Fortress's
  web sign-in reads the ID token instead.
- Session cookie: `digital-fortress.session`, which is `Secure`, `HttpOnly`, and
  `SameSite=Lax`.

For a local reference, see `DigitalFortress.AppHost/Authelia/configuration.yml`.

### Audiences

- **Web sign-in:** the ID token audience is the client ID. Authelia sets this
  automatically, and no extra audience configuration is needed.
- **Client API (`/api/manifest`):** accepts either the web session cookie or
  a signed JWT bearer access token whose audience is `Oidc__ApiAudience`
  (default `digital-fortress-api`) and whose `groups` claim supplies the user's roles.
  JWT validation checks the configured audience but does not distinguish
  access tokens from ID tokens. An ID token is rejected only when its
  `aud` does not include `Oidc__ApiAudience`; keep that value distinct from
  the web client ID and use an access token with that audience. **No audience
  setup is needed for the web deployment.**

### Native Authelia client

A native app needs a separate public client; it must not use the confidential
`digital-fortress` client's secret. The native client signs in through
`http://127.0.0.1:49152/oidc-callback` on Linux and Windows and through the
`digital-fortress:/oidc-callback` deep link on Android, so register both:

```yaml
identity_providers:
  oidc:
    lifespans:
      custom:
        digital-fortress-native:
          refresh_token: '30d'
    clients:
      - client_id: 'digital-fortress-native'
        client_name: 'Digital Fortress Native'
        client_secret: ''
        public: true
        lifespan: 'digital-fortress-native'
        claims_policy: 'digital-fortress'
        authorization_policy: 'one_factor'
        redirect_uris:
          - 'http://127.0.0.1:49152/oidc-callback'
          - 'digital-fortress:/oidc-callback'
        scopes: ['openid', 'groups', 'offline_access']
        response_types: ['code']
        grant_types: ['authorization_code', 'refresh_token']
        token_endpoint_auth_method: 'none'
        require_pkce: true
        pkce_challenge_method: 'S256'
        audience: ['digital-fortress-api']
        requested_audience_mode: 'explicit'
        access_token_signed_response_alg: 'RS256'
```

The `digital-fortress-native` lifespan keeps the app signed in across restarts
and updates. Without it, Authelia's default 90-minute refresh-token lifespan
applies, and the app asks for sign-in again once it has been closed longer than
that. Each refresh issues a new refresh token, so the 30 days count from the
app's last refresh.

The `access_token: ['groups']` entry in the `digital-fortress` claims policy places the
user's groups in the RS256 access JWT, which `/api/manifest` requires; Digital Fortress
does not call UserInfo. Authelia 4.39.15 accepts that setting but ignores it,
so use 4.39.16 or later. Authelia 4.39.28 was verified to accept a different
port on the registered `127.0.0.1` callback, issue a refresh token, and issue
an access JWT with the `digital-fortress-api` audience and `groups`, which
`/api/manifest` accepted with role filtering applied. Do not send the ID token
as the API bearer token.

### Reverse proxy and TLS

Digital Fortress serves plain HTTP on port 8080 and expects TLS to be terminated by the
ingress (for example, Traefik). Set
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`. The Helm chart sets it by default
(`forwardedHeaders.enabled`). With it, Digital Fortress:

- Uses `X-Forwarded-Proto` to build the `https://` OIDC callback.
- Uses `X-Forwarded-For` as the client address. `isInternal` depends on this.
  Without it, every client appears to come from the proxy's private address.

This setting trusts forwarded headers from any source. Make Digital Fortress reachable
only through the ingress, for example with a ClusterIP Service and, if needed,
a NetworkPolicy.

### Traefik forward-auth

Digital Fortress enforces OIDC itself and ignores forward-auth headers such as
`Remote-User` and `Remote-Groups`. A forward-auth middleware in front of Digital Fortress
is redundant. The recommended setup is to **leave it off Digital Fortress's route**.

If you keep it:

- Sign-in still works when Authelia and Digital Fortress share a parent domain, such as
  `auth.example.com` and `digital-fortress.example.com`. Authelia's SSO session
  completes the OIDC redirect without a prompt, and the browser sends the
  Authelia cookie with the `POST /signin-oidc` callback, so forward-auth lets
  it through. If they are on different sites, forward-auth redirects the
  callback POST and sign-in fails.
- `/api/manifest` bearer requests from a future native client must bypass
  forward-auth.
- **Sign-out:** Digital Fortress's sign-out (`POST /auth/logout`) clears only Digital Fortress's
  cookie and shows `/auth/signed-out`. It does not end the Authelia session,
  and forward-auth stays satisfied. The next visit signs in again without a
  prompt. To sign out completely, also visit Authelia's logout URL
  (`https://auth.example.com/logout`).

### Outbound connections

| Destination | When | Notes |
|---|---|---|
| OIDC authority (`/.well-known/openid-configuration`, JWKS, token endpoint) | First sign-in and periodically after | The pod itself must resolve the authority URL and trust its TLS certificate. If Authelia is in the same cluster, the public hostname must resolve from inside it. For a private CA, mount the CA bundle and set `SSL_CERT_FILE` or `SSL_CERT_DIR`. |
| Kubernetes API (`kubernetes.default.svc`) | Provider enabled | `list` and `watch` DigitalFortressSites, selected pods, and referenced ConfigMaps |
| OTLP endpoint | `OTEL_EXPORTER_OTLP_ENDPOINT` set | Optional telemetry |

If the authority cannot be reached, unauthenticated requests return `500`
instead of redirecting to sign-in.

### Health and readiness

`/health` and `/alive` are mapped in every environment and are anonymous.
`/health` reports readiness from registered health checks; `/alive` reports
only checks tagged `live`. Responses contain only the overall status, not
individual health-check details. The chart uses `/health` for readiness and
`/alive` for startup and liveness. These paths are reachable through the
application service; restrict them at the ingress or proxy if they should not
be externally reachable. The interactive UI remains sign-in protected; static
assets and `/auth/signed-out` are also anonymous.

`/` returns `302` (redirect to sign-in) when the IdP is reachable and `500`
when it is not. For an end-to-end check, `curl -sI
https://digital-fortress.example.com/` should return `302` with a `Location`
on the Authelia host whose `redirect_uri` is
`https://digital-fortress.example.com/signin-oidc`. Then sign in through a
browser.

### Browser security headers

The application adds `X-Content-Type-Options: nosniff`,
`Referrer-Policy: strict-origin-when-cross-origin`, and `X-Frame-Options: DENY`
to page, static-asset, and mapped-content responses. Override these defaults
with `SecurityHeaders__XContentTypeOptions`,
`SecurityHeaders__ReferrerPolicy`, or `SecurityHeaders__XFrameOptions` when
required by the deployment. No Content Security Policy is enabled by default;
it needs separate compatibility validation with the interactive Blazor app.

## Cross-namespace DigitalFortressSites

Digital Fortress discovers `DigitalFortressSite` resources across **all** namespaces. It uses
the cluster-wide list/watch API; there is no namespace filter to configure.
`DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` no longer limits discovery. Resources can be
placed alongside their applications.

Before upgrading from a single-namespace version, inspect DigitalFortressSites across
the entire cluster, not just the previously configured namespace. Additional
sites become visible, and duplicates or errors in any namespace can break the
catalog. The service account also needs the cluster-wide permissions below.

- **Minimum RBAC:** cluster-wide `list` and `watch` on `digitalfortresssites.digitalfortress.swick.app`,
  plus `list` and `watch` on referenced `configmaps` and selected `pods` in each
  resource's namespace. The
  chart grants these permissions cluster-wide unless `rbac.namespaces` is set;
  see [CRD and RBAC](#crd-and-rbac-without-helm).
  Digital Fortress does not use `get` on DigitalFortressSites.
- **`contentRef`** resolves in the `DigitalFortressSite`'s own namespace, not Digital Fortress's
  namespace. Missing resource namespace metadata is an error.
- **`podSelector.matchLabels`** optionally selects pods in the DigitalFortressSite's
  namespace. At least one Running, Ready, non-terminating pod makes the site
  available. Otherwise it remains visible as Offline with launches disabled;
  guides and authorized static content remain accessible. Web and native users
  can enable Hide offline apps (off initially, saved to their account). API failures
  remain errors, not an offline status. This replaces `workloadRef`, which is
  explicitly rejected until migrated. Update CRD, RBAC, app, and resources
  together; see the [pod-selector example](../chart/README.md#pod-selectors).
- **Duplicate IDs:** two `DigitalFortressSite` resources with the same `spec.id`,
  case-insensitive, fail the whole catalog, including when they are in
  different namespaces, one is offline, or a file entry
  overrides that ID.
- **Errors:** API, permission, configuration, and validation errors fail the
  catalog request rather than being skipped (see
  [Failure behavior](#failure-behavior-when-site_path-is-set)).
- **Change visibility:** a background watcher keeps an in-memory snapshot of
  all resources, selected pods, and referenced ConfigMaps.
  Catalog loads and content requests read that snapshot rather than the API.
  Changes appear live, without a restart: open web pages re-render, and
  signed-in native clients are notified over `/api/manifest/changes` and
  revalidate their manifest. While the watcher is synchronizing or has lost
  synchronization, the catalog and Kubernetes content fail closed with `503`;
  native clients hide their cached catalog until the server recovers.

## Migration and behavior parity

### Equivalent definitions

File-backed site (`sites/jellyfin/manifest.json`, plus `usage.md` and
`content/logo.png`):

```json
{
  "id": "jellyfin",
  "name": "Jellyfin",
  "description": "Movies and TV",
  "url": "https://jellyfin.example.com",
  "icon": "bi bi-film",
  "categories": ["media"],
  "roles": ["media"],
  "isPrivate": false,
  "isInternal": true,
  "apps": [
    { "name": "Jellyfin", "scheme": "jellyfin://", "store": "google",
      "storeId": "https://play.google.com/store/apps/details?id=org.jellyfin.mobile" },
    { "name": "Jellyfin", "scheme": "jellyfin://", "store": "apple",
      "storeId": "https://apps.apple.com/app/id1480192618" }
  ]
}
```

Equivalent `DigitalFortressSite`:

```yaml
apiVersion: v1
kind: ConfigMap
metadata:
  name: jellyfin-digital-fortress-content
  namespace: media
binaryData:
  logo.png: <base64>
---
apiVersion: digitalfortress.swick.app/v1alpha1
kind: DigitalFortressSite
metadata:
  name: jellyfin
  namespace: media
spec:
  id: jellyfin
  name: Jellyfin
  description: Movies and TV
  url: https://jellyfin.example.com
  icon: bi bi-film
  categories: [media]
  roles: [media]
  isPrivate: false
  isInternal: true
  usageInstructions: |
    Sign in with your homelab account.
  apps:
    - name: Jellyfin
      scheme: jellyfin://
      store: google
      storeId: https://play.google.com/store/apps/details?id=org.jellyfin.mobile
    - name: Jellyfin
      scheme: jellyfin://
      store: apple
      storeId: https://apps.apple.com/app/id1480192618
  contentRef:
    name: jellyfin-digital-fortress-content
```

Field mapping and differences:

- `usage.md` becomes `spec.usageInstructions`. In file manifests, a
  `usageInstructions` JSON property is always replaced by `usage.md` (or by
  an empty string when that file is absent).
- `content/<path>` becomes a ConfigMap key served at `/<id>/content/<key>`.
  ConfigMap keys are flat filenames, so nested paths such as
  `content/guides/setup.pdf` cannot be reproduced. Flatten them, for example
  to `setup.pdf`, and update links. ConfigMaps are limited to 1 MiB in total.
  `contentRef.key` exposes only one key.
- **App links:** `store` is a **single string**, not an array, and `storeId`
  is required. Valid values are `none`, `apple`, `macos`, `google`,
  `microsoft`, `windows`, and `linux`, case-insensitive. Use one app entry per
  store. In files, an unknown value or an array fails the whole catalog. In a
  `DigitalFortressSite`, an unknown value is logged and treated as `none`. Only
  `apple`, `google`, and `microsoft`/`windows` are shown, on iOS/macOS,
  Android, and Windows respectively.
- `id` in a `DigitalFortressSite` must match `^[a-z0-9]([-a-z0-9]*[a-z0-9])?$` (at most
  63 characters) and `name` must be non-empty. File IDs are not validated, so
  rename any file ID that does not fit before migrating.
- `roles`: an empty list or no list means any authenticated user.
  `isPrivate`: shown only in private browsing. `isInternal`: disabled for
  clients with a public IP (requires forwarded headers).

### Precedence and root metadata

- When the file source and Kubernetes define the same `id`, compared
  case-insensitively, the **file entry wins** silently. The `DigitalFortressSite` is
  ignored for both the list and the content. Duplicate IDs within Kubernetes,
  even across namespaces, are an error (see above).
- The Digital Fortress **name and description** come from the root `manifest.json` of
  the file source. With only Kubernetes, the name is `Digital Fortress` and the
  description is empty; `DigitalFortressSite` cannot set them. To keep them, leave
  `SITE_PATH` pointing to a directory that contains only the root
  `manifest.json` after all sites have moved.

### Incremental cutover

1. **File-only baseline.** Deploy with `SITE_PATH`,
   `KUBERNETES_SERVICE_HOST=""`, and the settings above. Verify sign-in, the
   site list for each role, app buttons, usage text, and every content URL.
2. **Enable Kubernetes.** Apply the CRD and cluster-wide RBAC. Before enabling
   the provider, inspect existing DigitalFortressSites in all namespaces for duplicates
   and invalid references. Then remove the `KUBERNETES_SERVICE_HOST` override
   and `automountServiceAccountToken: false` and roll out with the
   service-account token mounted. Previously existing DigitalFortressSites in any
   namespace will now appear unless a file entry overrides them. Check for
   catalog errors. **Rollback:** restore the override and roll out.
3. **Shadow each site.** For one site, apply its ConfigMap and a `DigitalFortressSite`
   in the application's namespace with the **same `id`**. Check it with
   `kubectl apply --dry-run=server -f site.yaml` first. Because the file entry
   wins, users see no change. However, Digital Fortress watches and validates the
   resource, so confirm the catalog still
   renders. A duplicate ID, schema problem, or missing ConfigMap or key breaks
   the catalog immediately. Before removing the file entry, verify the
   Kubernetes version using a separate, access-restricted staging Digital Fortress
   instance with `SITE_PATH` unset and Kubernetes access enabled. Register its
   OIDC callback and check visibility for each role, app links, usage text, and
   each content URL. Its root Digital Fortress metadata will use the Kubernetes defaults.
   **Rollback:** delete the `DigitalFortressSite`.
4. **Remove the file entry.** Delete that site's directory (or ConfigMap
   `items`) and restart Digital Fortress. Verify the site's visibility for each role,
   its apps, its usage text, and each `/<id>/content/<key>` URL.
   **Rollback:** restore the file entry and restart. The file entry takes
   precedence again.
5. Repeat steps 3 and 4 for each site. At the end, keep only the root
   `manifest.json` under `SITE_PATH` to preserve the Digital Fortress name and
   description.

Avoid CRD deletion during and after migration; it deletes every
`DigitalFortressSite` (see [CRD lifecycle](#crd-lifecycle-and-deletion)).
