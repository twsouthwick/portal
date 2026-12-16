# Kubernetes Deployment Specifications

These EARS specifications distinguish observed chart and provider behavior
(`[x]`), specified behavior not yet fully verified (`[ ]`), and explicit
non-wants (`[D]`). The approved image-version default has template and
local-test coverage; hosted packaging remains unverified.

- [x] **K8S-001** When the Helm chart is installed, it shall create a Digital Fortress Deployment and Service using the configured image and service type. Evidence: `chart/templates/deployment.yaml:1-35`, `chart/templates/service.yaml:1-11`, `chart/values.yaml:1-21`.
- [x] **K8S-002** When the chart deploys the web container, it shall configure OIDC values and container port 8080, matching the image's `ASPNETCORE_HTTP_PORTS` default, without setting `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE`; the Service shall target that port. Evidence: `chart/templates/deployment.yaml`, `chart/templates/service.yaml`, `DigitalFortress.Web/DigitalFortress.Web.csproj`; test: `.github/scripts/release-workflow.test.mjs`. The previous chart targeted 8081, where nothing listened (verified 2026-11-27 by running the image).
- [x] **K8S-003** When chart RBAC is enabled with default dependency settings, a ClusterRole and ClusterRoleBinding shall permit the release's Digital Fortress service account to list/watch DigitalFortressSites and get/list/watch ConfigMaps across all namespaces; their names shall distinguish releases with the same name in different namespaces. When RBAC is disabled, the chart shall omit these permissions. Revised for the owner-approved watcher design.
- [x] **K8S-004** When the CRD is installed, Kubernetes shall validate namespaced `DigitalFortressSite` objects against the declared metadata, app, role, visibility, and content-reference schema. Evidence: `chart/files/digitalfortresssites.digitalfortress.swick.app.yaml:1-86`.
- [x] **K8S-005** When example resources are enabled, the chart shall create an example ConfigMap and a `DigitalFortressSite` that references it. Evidence: `chart/templates/configmap.yaml:1-8`, `chart/templates/example-digitalfortresssite.yaml:1-23`.
- [x] **K8S-006** When the chart is installed with default values, it shall configure one replica and a ClusterIP service on port 8081. Evidence: `chart/templates/deployment.yaml:6,35`, `chart/values.yaml:1-21`.
- [ ] **K8S-007** When the chart is rendered without an explicit `image.tag` override, the Deployment shall use the chart's `appVersion` as its image tag. Evidence: `chart/templates/deployment.yaml`, `.github/scripts/release-workflow.test.mjs`.
- [x] **K8S-008** Where `forwardedHeaders.enabled` is true (the default), the chart shall set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so that `X-Forwarded-Proto` and `X-Forwarded-For` from the TLS-terminating proxy determine the OIDC callback scheme and client address. Evidence: `chart/templates/deployment.yaml`, `chart/values.yaml`; test: `.github/scripts/release-workflow.test.mjs`.

## Pod Selectors

Owner-approved replacement design (2026-11-30), implemented in:
`chart/files/digitalfortresssites.digitalfortress.swick.app.yaml`,
`chart/templates/rbac.yaml`. Rendered-chart tests:
`.github/scripts/release-workflow.test.mjs`. A disposable Kubernetes v1.34.2
API server admitted the CRD and passed 20 dry-run resource-validation cases,
including label boundaries, invalid DNS prefixes, namespace overrides, and
legacy objects/null. Production cluster pod reads remain unverified.

- [x] **K8S-009** When the CRD is installed, its optional `spec.podSelector` schema shall require a nonempty `matchLabels` map of valid Kubernetes label keys and values, reject namespace overrides and legacy `workloadRef`, and leave other undeclared fields subject to Kubernetes schema pruning.
- [x] **K8S-010** When chart RBAC is enabled with default dependency settings, its ClusterRole shall additionally grant cluster-wide core `pods` `list` and `watch` without pod get, write, or former apps workload permissions; when RBAC is disabled it shall omit these permissions.
- [x] **K8S-011** When rendering Kubernetes permissions, the chart shall grant no ClusterRole access to Secrets and shall limit Secret permissions to `get` and `update` on the selected Data Protection Secret through a namespaced Role; it shall grant no Secret create, patch, or delete permissions. Operator documentation shall identify the cluster-wide ConfigMap and pod list/watch grants and equivalent permissions required when chart RBAC is disabled. Evidence: `chart/templates/rbac.yaml`; test: `.github/scripts/release-workflow.test.mjs`.

## Operator Configuration

- [x] **K8S-012** When `crds.install` is true (the default), the chart shall render the `DigitalFortressSite` CRD with the `helm.sh/resource-policy: keep` annotation; when it is false, the chart shall omit the CRD.
- [x] **K8S-013** Where `oidc.nativeClientId`, `oidc.nativeScopes`, or `oidc.apiAudience` is nonempty, the chart shall set `Oidc__NativeClientId`, `Oidc__NativeScopes`, or `Oidc__ApiAudience` respectively; empty values shall omit the variable.
- [x] **K8S-014** Where `extraEnv`, `extraVolumes`, or `extraVolumeMounts` is set, the chart shall append those entries verbatim to the container environment, pod volumes, or container volume mounts.
- [x] **K8S-015** Where `podLabels` or `podAnnotations` is set, the chart shall add them to the pod template, and the chart's `app` selector label shall take precedence over a conflicting pod label.
- [x] **K8S-016** When the chart is rendered, it shall provide overridable HTTP startup and liveness probes for `/alive` and a readiness probe for `/health` on port 8080; when probe values are overridden, it shall render the supplied values.
- [x] **K8S-017** Where `imagePullSecrets` is set, the chart shall render it on the pod spec.
- [x] **K8S-018** When chart RBAC is enabled, `rbac.configMaps` and `rbac.pods` (default true) shall each control their rule; where `rbac.namespaces` is nonempty, enabled ConfigMap and pod rules shall be granted by a Role and RoleBinding in each listed namespace instead of the ClusterRole, while `DigitalFortressSite` list/watch remains cluster-wide.
- [x] **K8S-019** When the chart deploys the web application, it shall leave Kubernetes provider activation to environment-based auto-detection. For file-only deployments, the operator guide shall explain how to override `KUBERNETES_SERVICE_HOST` and ensure neither `KUBECONFIG` nor a home kubeconfig enables the provider; for Helm deployments with no kubeconfig, it shall also require disabling Data Protection Secret storage. Evidence: `chart/templates/deployment.yaml`, `docs/deployment.md`; test: `.github/scripts/release-workflow.test.mjs`.
- [D] **K8S-020** The release workflow shall not publish separate versioned plain-manifest CRD or RBAC assets; Helm OCI remains the chart release path, with source-pinned CRD instructions and externally managed RBAC for plain-manifest deployments.
- [ ] **K8S-021** When Data Protection values are omitted, the chart shall enable shared key storage using a release-named Secret; the chart shall retain that Secret on uninstall and shall not render it when it already exists. The chart shall allow storage to be disabled or an external Secret to be selected, and shall reject `replicaCount` greater than one when shared key storage is disabled. Local rendering evidence: `chart/templates/data-protection-secret.yaml`, `chart/templates/deployment.yaml`; test: `.github/scripts/release-workflow.test.mjs`.
- [x] **K8S-022** When shared key storage is enabled, the chart shall configure the application to use the generated or selected Secret, and shall grant the release service account only `get` and `update` access to that named Secret through a Role in the release namespace when chart RBAC is enabled. When `dataProtection.existingSecret` is configured, the chart shall not create that externally managed Secret. Evidence: `chart/templates/deployment.yaml`, `chart/templates/rbac.yaml`; test: `.github/scripts/release-workflow.test.mjs`.
- [x] **K8S-023** When no image pull settings are overridden, the chart shall use `IfNotPresent` and no pull secrets; where `imagePullSecrets` is configured, the chart shall render those references without embedding registry credentials in chart values. Evidence: `chart/values.yaml`, `chart/templates/deployment.yaml`; test: `.github/scripts/release-workflow.test.mjs`.

## User profile storage (proposed for issue #93)

- [ ] **K8S-024** When the profile CRD is installed, Kubernetes shall recognize a namespaced `DigitalFortressUserProfile` resource in `digitalfortress.swick.app/v1alpha1` whose schema validates the versioned profile, bounded personal-site fields, and server-owned generation/migration metadata. Before a create or update, the provider shall require migration state to be a JSON object of at most 64 KiB serialized UTF-8 and the complete serialized resource to be at most 1 MiB.
- [ ] **K8S-025** When profile storage is configured, the chart shall pass an operator-supplied stable opaque instance ID and optional profile namespace to the application; the namespace shall default to the Helm release namespace. When the instance ID is absent, profile storage shall be unconfigured and profile API operations shall report `503`, without an in-memory or ephemeral fallback.
- [ ] **K8S-026** When chart RBAC is enabled, the release service account shall receive only `get`, `create`, `update`, `list`, and `watch` on profile resources in the configured namespace through a namespaced Role; it shall not receive cluster-wide profile access, and profile permissions shall remain separate from managed-catalog permissions.
- [ ] **K8S-027** When `crds.install` is true, the chart shall install and retain the profile CRD on uninstall; when false, it shall omit it for external management without adopting or silently installing it. Documentation shall describe upgrades, uninstall/reinstall ownership, backups/retention, and that deliberate CRD deletion deletes all stored profiles.
- [ ] **K8S-028** Before profile data is used in production, operator documentation shall require configuring and verifying Kubernetes API-server encryption at rest for the profile custom resource on Kubernetes 1.26 or later; Secret-only encryption shall not be represented as protecting this CRD, and the application shall not require application-managed encryption keys.
- [ ] **K8S-029** When profile storage is disabled, unconfigured, or unavailable, the provider shall report the condition explicitly and profile operations shall fail with `503`; managed-catalog availability shall remain independent, and the provider shall never claim success after writing only to ephemeral storage.
- [ ] **K8S-030** When the configured instance ID changes, the application shall select a new profile scope without joining or automatically migrating old profiles; the old resources shall remain retained and become accessible again only when the original instance ID is restored.
- [ ] **K8S-031** When profile monitoring lists and watches Kubernetes resources, it shall use only the configured profile namespace, complete all list pages before starting from the returned resource version, handle bookmarks and expired cursors, and retry failures with bounded backoff without weakening the encryption-at-rest prerequisite.
- [x] **K8S-032** When `rbac.create=false`, the chart shall omit profile Role and RoleBinding resources; operator documentation shall require equivalent `get`, `create`, `update`, `list`, and `watch` permissions in the configured profile namespace regardless of managed-catalog dependency namespaces.

## User usage storage (approved under owner delegation; issue #126)

- [x] **K8S-033** While profile storage is configured, the application shall store each account's Most Used counts in a namespaced `DigitalFortressUserUsage` resource named `usage-` plus the profile identity hash in the profile namespace, and the chart shall install its CRD with the profile CRD under `crds.install`.
- [x] **K8S-034** When the chart creates profile RBAC, the namespaced profile Role shall grant only `get`, `create`, and `update` on `digitalfortressuserusages`, and no watcher shall observe usage resources.
- [x] **K8S-035** When operators deploy profile storage, the documentation shall require the usage resource in API-server encryption at rest alongside profiles, and describe equivalent CRD and permissions for `crds.install=false` and `rbac.create=false` and that deleting the usage CRD deletes stored counts.

## Production Pod Defaults

- [x] **K8S-036** When the chart renders the web Deployment, it shall default to a Restricted-compatible security context: non-root UID/GID 1654, `fsGroup` 1654, `RuntimeDefault` seccomp, no privilege escalation, a read-only root filesystem, and all Linux capabilities dropped; pod and container security-context values shall remain overridable.
- [x] **K8S-037** When the chart renders the web Deployment, it shall default to CPU/memory requests of `100m`/`256Mi` and limits of `1`/`512Mi`; operators shall be able to override these resource values.
- [x] **K8S-038** When the chart renders the web Deployment, it shall provide a writable `emptyDir` mounted at `/tmp` so the non-root application can use temporary files with the root filesystem read-only.
