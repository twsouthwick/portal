# Kubernetes Deployment Specifications

These EARS specifications distinguish observed chart and provider behavior
(`[x]`) from specified behavior not yet fully verified (`[ ]`). The approved
image-version default has template and local-test coverage; hosted packaging
remains unverified.

- [x] **K8S-001** When the Helm chart is installed, it shall create a Digital Fortress Deployment and Service using the configured image and service type. Evidence: `chart/templates/deployment.yaml:1-35`, `chart/templates/service.yaml:1-11`, `chart/values.yaml:1-21`.
- [x] **K8S-002** When the chart deploys the web container, it shall configure OIDC values and container port 8080, matching the image's `ASPNETCORE_HTTP_PORTS` default, without setting `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE`; the Service shall target that port. Evidence: `chart/templates/deployment.yaml`, `chart/templates/service.yaml`, `DigitalFortress.Web/DigitalFortress.Web.csproj`; test: `.github/scripts/release-workflow.test.mjs`. The previous chart targeted 8081, where nothing listened (verified 2026-11-27 by running the image).
- [x] **K8S-003** When chart RBAC is enabled, a ClusterRole and ClusterRoleBinding shall permit the release's Digital Fortress service account to list/watch DigitalFortressSites and get/list/watch ConfigMaps across all namespaces; their names shall distinguish releases with the same name in different namespaces. When RBAC is disabled, the chart shall omit these permissions. Revised for the owner-approved watcher design.
- [x] **K8S-004** When the CRD is installed, Kubernetes shall validate namespaced `DigitalFortressSite` objects against the declared metadata, app, role, visibility, and content-reference schema. Evidence: `chart/templates/crds/digitalfortresssites.digitalfortress.swick.app.yaml:1-86`.
- [x] **K8S-005** When example resources are enabled, the chart shall create an example ConfigMap and a `DigitalFortressSite` that references it. Evidence: `chart/templates/configmap.yaml:1-8`, `chart/templates/example-digitalfortresssite.yaml:1-23`.
- [x] **K8S-006** When the chart is installed with default values, it shall configure one replica and a ClusterIP service on port 8081. Evidence: `chart/templates/deployment.yaml:6,35`, `chart/values.yaml:1-21`.
- [ ] **K8S-007** When the chart is rendered without an explicit `image.tag` override, the Deployment shall use the chart's `appVersion` as its image tag. Evidence: `chart/templates/deployment.yaml`, `.github/scripts/release-workflow.test.mjs`.
- [x] **K8S-008** Where `forwardedHeaders.enabled` is true (the default), the chart shall set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so that `X-Forwarded-Proto` and `X-Forwarded-For` from the TLS-terminating proxy determine the OIDC callback scheme and client address. Evidence: `chart/templates/deployment.yaml`, `chart/values.yaml`; test: `.github/scripts/release-workflow.test.mjs`.

## Pod Selectors

Owner-approved replacement design (2026-11-30), implemented in:
`chart/templates/crds/digitalfortresssites.digitalfortress.swick.app.yaml`,
`chart/templates/rbac.yaml`. Rendered-chart tests:
`.github/scripts/release-workflow.test.mjs`. A disposable Kubernetes v1.34.2
API server admitted the CRD and passed 20 dry-run resource-validation cases,
including label boundaries, invalid DNS prefixes, namespace overrides, and
legacy objects/null. Production cluster pod reads remain unverified.

- [x] **K8S-009** When the CRD is installed, its optional `spec.podSelector` schema shall require a nonempty `matchLabels` map of valid Kubernetes label keys and values, reject namespace overrides and legacy `workloadRef`, and leave other undeclared fields subject to Kubernetes schema pruning.
- [x] **K8S-010** When chart RBAC is enabled, its ClusterRole shall additionally grant cluster-wide core `pods` `list` and `watch` without pod get, write, or former apps workload permissions; when RBAC is disabled it shall omit these permissions.
- [x] **K8S-011** When documenting or rendering watch permissions, the chart shall add no Secret access or write verbs, and its operator documentation shall identify the expanded cluster-wide ConfigMap and pod list/watch grants and the equivalent permissions required when chart RBAC is disabled.
