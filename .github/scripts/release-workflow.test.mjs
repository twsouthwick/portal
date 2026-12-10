import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { execFileSync } from 'node:child_process';

const buildWorkflow = (await readFile(new URL('../workflows/build.yaml', import.meta.url), 'utf8')).replaceAll('\r\n', '\n');
const webProject = await readFile(new URL('../../DigitalFortress.Web/DigitalFortress.Web.csproj', import.meta.url), 'utf8');
const chartValues = await readFile(new URL('../../chart/values.yaml', import.meta.url), 'utf8');
const deployment = await readFile(new URL('../../chart/templates/deployment.yaml', import.meta.url), 'utf8');

const job = (name) => {
  const start = buildWorkflow.indexOf(`\n  ${name}:\n`);
  assert.notEqual(start, -1, `${name} job`);
  const next = buildWorkflow.slice(start + 1).search(/\n  [\w-]+:\n/);
  return next === -1 ? buildWorkflow.slice(start) : buildWorkflow.slice(start, start + 1 + next);
};

// @spec DELIVERY-001
test('frontend generation refreshes Content before the SDK discovers static assets', () => {
  const target = webProject.match(/<Target Name="CompileTypeScript"[\s\S]*?<\/Target>/)?.[0];
  assert.ok(target, 'frontend build target exists');
  assert.match(target, /BeforeTargets="ResolveProjectStaticWebAssets"/);
  assert.match(target, /<Content Remove="wwwroot\/dist\/\*\*" \/>/);
  assert.match(target, /<Content Include="wwwroot\/dist\/\*\*" \/>/);
  assert.ok(target.indexOf('<Content Remove=') < target.indexOf('<Exec '),
    'remove evaluation-time items before the bundler deletes stale files');
  assert.ok(target.indexOf('<Content Include=') > target.lastIndexOf('<Exec '),
    'include only current files after the bundler has cleaned and rebuilt its output');
});

// @spec DELIVERY-002 DELIVERY-032
test('server image is compiled with Native AOT per architecture on matching runners', () => {
  assert.match(webProject, /<PublishAot>true<\/PublishAot>/);
  assert.match(webProject, /<ContainerBaseImage>mcr\.microsoft\.com\/dotnet\/runtime-deps:11\.0-resolute-chiseled-extra<\/ContainerBaseImage>/);
  assert.match(webProject, /ContainerEnvironmentVariable Include="ASPNETCORE_HTTP_PORTS" Value="8080"/);
  assert.doesNotMatch(webProject, /dotnet\/aspnet:/);
  const image = job('server-image');
  assert.match(image, /runner: ubuntu-24\.04\n\s+rid: linux-x64\n\s+arch: amd64/);
  assert.match(image, /runner: ubuntu-24\.04-arm\n\s+rid: linux-arm64\n\s+arch: arm64/);
  assert.match(image, /runs-on: \$\{\{ matrix\.runner \}\}/);
  assert.match(image, /dotnet publish DigitalFortress\.Web\/DigitalFortress\.Web\.csproj[\s\S]*--runtime \$\{\{ matrix\.rid \}\}[\s\S]*\/t:PublishContainer/);
  assert.match(image, /\/p:ContainerImageFormat=OCI/);
  assert.match(job('server'), /dotnet test DigitalFortress\.slnx/);
  assert.doesNotMatch(job('server'), /PublishContainer/);
});

// @spec DELIVERY-013 DELIVERY-014 DELIVERY-032
test('server image resolves a nonempty MinVer version after restoring the project', () => {
  const image = job('server-image');
  const restore = image.indexOf('dotnet restore DigitalFortress.Web/DigitalFortress.Web.csproj');
  const version = image.indexOf('- name: Determine version');
  assert.ok(restore >= 0 && restore < version, 'restore precedes version resolution');
  assert.match(image, /version="\$\(dotnet msbuild DigitalFortress\.Web\/DigitalFortress\.Web\.csproj -target:MinVer -getProperty:MinVerVersion\)"/);
  assert.match(image, /test -n "\$version"/);
  assert.match(image, /\/p:Version=\$\{\{ steps\.version\.outputs\.version \}\}/);
});

// @spec DELIVERY-033
test('Native AOT publish fails on IL warnings outside the reviewed allowlist', () => {
  const image = job('server-image');
  assert.match(image, /tee "\$RUNNER_TEMP\/aot-publish\.log"/);
  assert.match(image, /node \.github\/scripts\/aot-warnings\.mjs "\$RUNNER_TEMP\/aot-publish\.log" \.github\/aot-warnings\.allow\.txt/);
});

// @spec DELIVERY-034
// @spec SITE-031 SITE-033 SITE-046 AUTH-006
test('each architecture executes the published Native AOT regressions before packaging', async () => {
  const image = job('server-image');
  const regressions = image.indexOf('- name: Test Native AOT watch decoding and antiforgery persistence');
  const packaging = image.indexOf('- name: Publish Native AOT OCI archive');
  assert.ok(regressions >= 0 && regressions < packaging, 'runtime regressions precede image packaging');
  const step = image.slice(regressions, packaging);
  assert.match(step, /dotnet publish DigitalFortress\.AotSmokeTests\/DigitalFortress\.AotSmokeTests\.csproj/);
  assert.match(step, /--runtime \$\{\{ matrix\.rid \}\}/);
  assert.match(step, /--output "\$RUNNER_TEMP\/aot-smoke"/);
  assert.match(step, /"\$RUNNER_TEMP\/aot-smoke\/DigitalFortress\.AotSmokeTests"/);
  const project = await readFile(new URL('../../DigitalFortress.AotSmokeTests/DigitalFortress.AotSmokeTests.csproj', import.meta.url), 'utf8');
  assert.match(project, /<PublishAot>true<\/PublishAot>/);
});

// @spec DELIVERY-034
test('each Native AOT image is smoke-tested before it is uploaded for publishing', () => {
  const image = job('server-image');
  const smoke = image.indexOf('Smoke test container');
  const upload = image.indexOf('actions/upload-artifact');
  assert.ok(smoke > 0 && upload > smoke, 'smoke test precedes upload');
  const setup = image.indexOf('uses: docker/setup-docker-action@v5');
  assert.ok(setup >= 0 && setup < smoke, 'OCI-capable image store precedes smoke test');
  assert.match(image.slice(setup, smoke), /"containerd-snapshotter": true/);
  assert.match(image, /docker image load --input "\$RUNNER_TEMP\/digital-fortress-linux-\$\{\{ matrix\.arch \}\}\.tar"/);
  assert.match(image, /ASPNETCORE_ENVIRONMENT=Development/);
  assert.match(image, /ASPNETCORE_HTTP_PORTS=8080/);
  assert.match(image, /Oidc__RequireHttpsMetadata=false/);
  assert.match(image, /\/alive/);
  assert.match(image, /\/_framework\/blazor\.web\.js/);
  for (const [asset, contentType] of [['js', 'text/javascript'], ['css', 'text/css']]) {
    assert.match(image, new RegExp(`curl[^\\n]*--write-out[^\\n]*http://localhost:8080/dist/app\\.${asset}`));
    assert.match(image, new RegExp(`test "\\$${asset}_status" = 200`));
    assert.match(image, new RegExp(`grep -qi 'Content-Type: ${contentType}' "\\$RUNNER_TEMP/${asset}-headers.txt"`));
  }
  assert.doesNotMatch(image, /curl[^\n]*(?:--location| -L\b)/);
  assert.match(image, /\/api\/manifest[\s\S]*401[\s\S]*application\/problem\+json/);
});

// @spec DELIVERY-002 DELIVERY-005 DELIVERY-013 DELIVERY-014 DELIVERY-015 DELIVERY-016 DELIVERY-035
test('container release workflow uses MinVer channels and publishes both Linux architectures', () => {
  assert.doesNotMatch(buildWorkflow, /ContainerRuntimeIdentifiers=/);
  assert.doesNotMatch(buildWorkflow, /dotnet publish[\s\S]{0,200}--no-restore/);
  assert.match(buildWorkflow, /containerTags/);
  assert.match(buildWorkflow, /MinVerVersion/);
  const publish = job('publish');
  assert.match(publish, /actions\/download-artifact/);
  assert.doesNotMatch(publish, /dotnet publish/);
  const setup = publish.indexOf('uses: docker/setup-docker-action@v5');
  const load = publish.indexOf('docker image load');
  assert.ok(setup >= 0 && setup < load, 'OCI-capable image store precedes archive load');
  assert.match(publish.slice(setup, load), /"containerd-snapshotter": true/);
  assert.match(publish, /docker image load --input "\$RUNNER_TEMP\/server-images\/server-image-linux-\$arch\/digital-fortress-linux-\$arch\.tar"/);
  assert.match(publish, /docker tag digital-fortress:smoke "ghcr\.io\/\$IMAGE_REPOSITORY:\$VERSION-linux-\$arch"/);
  assert.match(publish, /docker push "ghcr\.io\/\$IMAGE_REPOSITORY:\$VERSION-linux-\$arch"/);
  assert.match(publish, /docker buildx imagetools create --tag "ghcr\.io\/\$IMAGE_REPOSITORY:\$tag"[^\n]*"ghcr\.io\/\$IMAGE_REPOSITORY:\$VERSION-linux-amd64"[^\n]*"ghcr\.io\/\$IMAGE_REPOSITORY:\$VERSION-linux-arm64"/);
  assert.match(buildWorkflow, /docker buildx imagetools inspect/);
  assert.match(buildWorkflow, /grep -Eq 'Platform:\[\[:space:\]\]\+linux\/amd64'/);
  assert.match(buildWorkflow, /grep -Eq 'Platform:\[\[:space:\]\]\+linux\/arm64'/);
  assert.match(buildWorkflow, /printf '%s\\n' "\$IMAGE_TAGS" \| tr ';' '\\n'/);
  assert.match(buildWorkflow, /helm package \.\/chart --version "\$VERSION" --app-version "\$VERSION"/);
  assert.doesNotMatch(buildWorkflow, /ContainerImageTags=.*latest/);
  assert.match(buildWorkflow, /node --test \.github\/scripts\/\*\.test\.mjs/);
  assert.match(buildWorkflow, /helm template digital-fortress \.\/chart/);
});

// @spec K8S-007
test('Helm defaults to the chart appVersion while preserving explicit image tag overrides', () => {
  assert.match(chartValues, /tag:\s*""/);
  assert.match(deployment, /\.Values\.image\.tag \| default \.Chart\.AppVersion/);
});

const service = await readFile(new URL('../../chart/templates/service.yaml', import.meta.url), 'utf8');

// @spec K8S-002
test('chart targets the port the image listens on', () => {
  assert.match(webProject, /<ContainerPort Include="8080" \/>/);
  assert.match(deployment, /containerPort: 8080/);
  assert.match(service, /targetPort: 8080/);
  assert.doesNotMatch(deployment + service, /8081\s*$/m);
});

// @spec K8S-008
test('chart trusts forwarded headers from the ingress by default', () => {
  assert.match(chartValues, /forwardedHeaders:\s*\n\s+enabled: true/);
  assert.match(deployment, /if \.Values\.forwardedHeaders\.enabled[\s\S]*?name: ASPNETCORE_FORWARDEDHEADERS_ENABLED\s+value: "true"/);
});

// @spec K8S-002 K8S-003 K8S-008 K8S-009 K8S-010 K8S-011
test('Helm renders cross-namespace reads and chart runtime settings', () => {
  const render = (namespace, overrides = []) => execFileSync('helm', [
    'template', 'digital-fortress', './chart', '--namespace', namespace,
    '--set', 'oidc.authority=https://identity.example.com',
    '--set', 'oidc.existingSecret=digital-fortress-oidc',
    ...overrides,
  ], { encoding: 'utf8' });
  const first = render('first');
  const second = render('second');
  assert.match(first, /kind: ClusterRole\nmetadata:\n  name: first-digital-fortress-digital-fortress-reader/);
  assert.match(second, /kind: ClusterRole\nmetadata:\n  name: second-digital-fortress-digital-fortress-reader/);
  assert.match(first, /kind: ClusterRoleBinding\nmetadata:\n  name: first-digital-fortress-digital-fortress-reader/);
  assert.match(first, /roleRef:\n  apiGroup: rbac.authorization.k8s.io\n  kind: ClusterRole\n  name: first-digital-fortress-digital-fortress-reader/);
  assert.match(first, /subjects:\n  - kind: ServiceAccount\n    name: digital-fortress-digital-fortress\n    namespace: first/);
  assert.match(first, /resources: \["digitalfortresssites"\]\n    verbs: \["list", "watch"\]/);
  assert.match(first, /resources: \["configmaps"\]\n    verbs: \["get", "list", "watch"\]/);
  assert.match(first, /apiGroups: \[""\]\n    resources: \["pods"\]\n    verbs: \["list", "watch"\]/);
  const firstClusterRole = first.split('---').find((doc) => /kind: ClusterRole\n/.test(doc));
  assert.doesNotMatch(firstClusterRole, /resources: \["secrets"\]/);
  assert.doesNotMatch(first, /apiGroups: \["apps"\]/);
  assert.match(first, /podSelector:\n\s+type: object\n\s+required:\n\s+- matchLabels/);
  assert.match(first, /matchLabels:\n\s+type: object\n\s+minProperties: 1/);
  assert.match(first, /not:\n\s+required:\n\s+- workloadRef/);
  assert.match(first, /rule: '!has\(self.__namespace__\)'/);
  assert.match(first, /targetPort: 8080/);
  assert.match(first, /containerPort: 8080/);
  assert.match(first, /name: ASPNETCORE_FORWARDEDHEADERS_ENABLED\s+value: "true"/);
  assert.match(first, /kind: Role\nmetadata:\n  name: digital-fortress-dp\n  namespace: first/);
  assert.match(first, /resourceNames: \["digital-fortress-data-protection"\]\n    verbs: \["get", "update"\]/);
  assert.doesNotMatch(first, /DIGITAL_FORTRESS_KUBERNETES_NAMESPACE/);
  assert.doesNotMatch(first, /verbs: \["(create|patch|delete|deletecollection)"\]/);
  assert.doesNotMatch(render('first', ['--set', 'rbac.create=false']), /kind: ClusterRole(?:Binding)?\n/);
  assert.doesNotMatch(render('first', ['--set', 'forwardedHeaders.enabled=false']), /ASPNETCORE_FORWARDEDHEADERS_ENABLED/);
});

// @spec K8S-012 K8S-013 K8S-014 K8S-015 K8S-016 K8S-017 K8S-018 K8S-019 K8S-021 K8S-024 K8S-025 K8S-026 K8S-027 K8S-032 K8S-033 K8S-034
test('Helm exposes operator configuration without changing default workloads', async () => {
  const { writeFile, mkdtemp } = await import('node:fs/promises');
  const { tmpdir } = await import('node:os');
  const { join } = await import('node:path');
  const render = (values, overrides = []) => {
    const args = ['template', 'digital-fortress', './chart', '--namespace', 'apps',
      '--set', 'oidc.authority=https://identity.example.com',
      '--set', 'oidc.existingSecret=digital-fortress-oidc', ...overrides];
    return values ? execFileSync('helm', [...args, '-f', values], { encoding: 'utf8' })
      : execFileSync('helm', args, { encoding: 'utf8' });
  };
  const defaults = render();
  assert.match(defaults, /kind: CustomResourceDefinition\nmetadata:\n  name: digitalfortresssites\.digitalfortress\.swick\.app\n  annotations:\n    helm\.sh\/resource-policy: keep/);
  assert.match(defaults, /kind: CustomResourceDefinition\nmetadata:\n  name: digitalfortressuserprofiles\.digitalfortress\.swick\.app/);
  const defaultClusterRole = defaults.split('---').find((doc) => /kind: ClusterRole\n/.test(doc));
  assert.doesNotMatch(defaultClusterRole, /digitalfortressuserprofiles/);
  assert.doesNotMatch(defaults, /resources: \["digitalfortressuserprofiles"\]/);
  assert.match(defaults, /kind: CustomResourceDefinition\nmetadata:\n  name: digitalfortressuserusages\.digitalfortress\.swick\.app\n  annotations:\n    helm\.sh\/resource-policy: keep/);
  assert.doesNotMatch(defaults, /resources: \["digitalfortressuserusages"\]/);
  assert.doesNotMatch(defaults, /name: UserProfile__InstanceId/);
  const configured = render(null, [
    '--set', 'userProfile.instanceId=stable-instance',
    '--set', 'userProfile.namespace=profiles',
    '--set', 'rbac.namespaces[0]=managed-sites',
  ]);
  assert.match(configured, /name: UserProfile__InstanceId\s+value: "stable-instance"/);
  assert.match(configured, /name: UserProfile__Namespace\s+value: "profiles"/);
  const profileRole = configured.split('---').find((doc) =>
    /kind: Role\n/.test(doc) && /resources: \["digitalfortressuserprofiles"\]/.test(doc));
  assert.match(profileRole, /namespace: profiles/);
  assert.match(profileRole, /verbs: \["get", "create", "update", "list", "watch"\]/);
  assert.match(profileRole, /resources: \["digitalfortressuserusages"\]\n    verbs: \["get", "create", "update"\]\n/);
  const configuredClusterRole = configured.split('---').find((doc) => /kind: ClusterRole\n/.test(doc));
  assert.doesNotMatch(configuredClusterRole, /digitalfortressuserprofiles/);
  assert.doesNotMatch(configuredClusterRole, /digitalfortressuserusages/);
  for (const namespace of ['first', 'second']) {
    const output = execFileSync('helm', [
      'template', 'digital-fortress', './chart', '--namespace', namespace,
      '--set', 'oidc.authority=https://identity.example.com',
      '--set', 'oidc.existingSecret=digital-fortress-oidc',
      '--set', 'userProfile.instanceId=stable-instance',
      '--set', 'userProfile.namespace=profiles',
    ], { encoding: 'utf8' });
    const name = `${namespace}-digital-fortress-user-profiles`;
    assert.match(output, new RegExp(`kind: Role\\nmetadata:\\n  name: ${name}\\n  namespace: profiles`));
    assert.match(output, new RegExp(`kind: RoleBinding\\nmetadata:\\n  name: ${name}\\n  namespace: profiles[\\s\\S]*?kind: Role\\n  name: ${name}`));
  }
  assert.doesNotMatch(render(null, ['--set', 'rbac.create=false']), /kind: (?:Cluster)?Role\n/);
  assert.doesNotMatch(render(null, [
    '--set', 'rbac.create=false',
    '--set', 'userProfile.instanceId=stable-instance',
    '--set', 'userProfile.namespace=profiles',
  ]), /kind: (?:Cluster)?Role(?:Binding)?\n/);
  assert.doesNotMatch(defaults, /name: KUBERNETES_SERVICE_HOST/);
  assert.doesNotMatch(defaults, /Oidc__Native|Oidc__ApiAudience|imagePullSecrets/);
  assert.match(defaults, /resources: \["configmaps"\]/);
  assert.match(defaults, /resources: \["pods"\]/);

  const dir = await mkdtemp(join(tmpdir(), 'df-chart-'));
  const values = join(dir, 'values.yaml');
  await writeFile(values, `
crds:
  install: false
oidc:
  nativeClientId: digital-fortress-native
  nativeScopes: openid groups offline_access
  apiAudience: custom-api
extraEnv:
  - name: SITE_PATH
    value: /sites
  - name: KUBERNETES_SERVICE_HOST
    value: ""
extraVolumes:
  - name: sites
    configMap:
      name: root-catalog
extraVolumeMounts:
  - name: sites
    mountPath: /sites
podLabels:
  app: ignored
  team: platform
podAnnotations:
  example.com/scrape: "true"
podSecurityContext:
  runAsUser: 1000
containerSecurityContext:
  readOnlyRootFilesystem: false
resources:
  limits:
    memory: 256Mi
livenessProbe:
  tcpSocket:
    port: 8080
readinessProbe:
  tcpSocket:
    port: 8080
startupProbe:
  tcpSocket:
    port: 8080
imagePullSecrets:
  - name: registry
rbac:
  pods: false
  namespaces: [team-a, team-b]
`);
  const custom = render(values);
  assert.doesNotMatch(custom, /kind: CustomResourceDefinition/);
  assert.match(custom, /name: Oidc__NativeClientId\s+value: "digital-fortress-native"/);
  assert.match(custom, /name: Oidc__NativeScopes\s+value: "openid groups offline_access"/);
  assert.match(custom, /name: Oidc__ApiAudience\s+value: "custom-api"/);
  assert.match(custom, /- name: SITE_PATH\n\s+value: \/sites/);
  assert.match(custom, /- name: KUBERNETES_SERVICE_HOST\n\s+value: ""/);
  assert.match(custom, /volumeMounts:[\s\S]*?- mountPath: \/sites\n\s+name: sites/);
  assert.match(custom, /volumes:[\s\S]*?- configMap:\n\s+name: root-catalog\n\s+name: sites/);
  assert.match(custom, /labels:\n\s+app: digital-fortress-digital-fortress\n\s+team: platform/);
  assert.match(custom, /annotations:\n\s+example\.com\/scrape: "true"/);
  assert.match(custom, /runAsUser: 1000/);
  assert.match(custom, /readOnlyRootFilesystem: false/);
  assert.match(custom, /resources:\n[\s\S]*?limits:\n[\s\S]*?memory: 256Mi/);
  for (const probe of ['livenessProbe', 'readinessProbe', 'startupProbe']) {
    assert.match(custom, new RegExp(`${probe}:\\n\\s+tcpSocket:\\n\\s+port: 8080`));
  }
  assert.match(custom, /imagePullSecrets:\n\s+- name: registry/);
  assert.doesNotMatch(custom, /resources: \["pods"\]/);
  const clusterRole = custom.split('---').find((doc) => /kind: ClusterRole\n/.test(doc));
  assert.match(clusterRole, /digitalfortresssites/);
  assert.doesNotMatch(clusterRole, /configmaps/);
  for (const namespace of ['team-a', 'team-b']) {
    assert.match(custom, new RegExp(`kind: Role\\nmetadata:\\n  name: apps-digital-fortress-digital-fortress-reader\\n  namespace: ${namespace}\\nrules:\\n  - apiGroups: \\[""\\]\\n    resources: \\["configmaps"\\]\\n    verbs: \\["get", "list", "watch"\\]`));
    assert.match(custom, new RegExp(`kind: RoleBinding\\nmetadata:\\n  name: apps-digital-fortress-digital-fortress-reader\\n  namespace: ${namespace}\\nroleRef:\\n  apiGroup: rbac.authorization.k8s.io\\n  kind: Role`));
  }
  assert.match(custom, /resources: \["secrets"\]\n    resourceNames: \["digital-fortress-data-protection"\]\n    verbs: \["get", "update"\]/);
  assert.doesNotMatch(custom, /verbs: \["(create|patch|delete|deletecollection)"\]/);

  const fileOnly = render(values, ['--set', 'dataProtection.enabled=false']);
  assert.match(fileOnly, /- name: SITE_PATH\n\s+value: \/sites/);
  assert.match(fileOnly, /- name: KUBERNETES_SERVICE_HOST\n\s+value: ""/);
  assert.match(fileOnly, /replicas: 1/);
  assert.doesNotMatch(fileOnly, /kind: Secret\n|DataProtection__KeyRing__SecretName|DataProtection__KeyRing__Namespace|resources: \["secrets"\]/);
});

// @spec K8S-016 K8S-036 K8S-037 K8S-038
test('Helm defaults to restricted pod settings, bounded resources, and HTTP probes', () => {
  const output = execFileSync('helm', [
    'template', 'digital-fortress', './chart', '--namespace', 'apps',
    '--set', 'oidc.authority=https://identity.example.com',
    '--set', 'oidc.existingSecret=digital-fortress-oidc',
  ], { encoding: 'utf8' });

  assert.match(output, /securityContext:\n\s+fsGroup: 1654\n\s+runAsGroup: 1654\n\s+runAsNonRoot: true\n\s+runAsUser: 1654\n\s+seccompProfile:\n\s+type: RuntimeDefault/);
  assert.match(output, /securityContext:\n\s+allowPrivilegeEscalation: false\n\s+capabilities:\n\s+drop:\n\s+- ALL\n\s+readOnlyRootFilesystem: true/);
  assert.match(output, /resources:\n\s+limits:\n\s+cpu: "?1"?\n\s+memory: 512Mi\n\s+requests:\n\s+cpu: 100m\n\s+memory: 256Mi/);
  assert.match(output, /startupProbe:[\s\S]*?path: \/alive\n\s+port: 8080/);
  assert.match(output, /livenessProbe:[\s\S]*?path: \/alive\n\s+port: 8080/);
  assert.match(output, /readinessProbe:[\s\S]*?path: \/health\n\s+port: 8080/);
  assert.match(output, /volumeMounts:\n\s+- name: tmp\n\s+mountPath: \/tmp/);
  assert.match(output, /volumes:\n\s+- name: tmp\n\s+emptyDir: \{\}/);
});

// @spec K8S-019 K8S-021 K8S-022
test('Helm opts into retained Data Protection keys by default with opt-out and external Secret support', async () => {
  const render = (overrides = []) => execFileSync('helm', [
    'template', 'digital-fortress', './chart', '--namespace', 'apps',
    '--set', 'oidc.authority=https://identity.example.com',
    '--set', 'oidc.existingSecret=digital-fortress-oidc',
    ...overrides,
  ], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });

  const defaults = render();
  assert.match(defaults, /replicas: 1/);
  assert.match(defaults, /kind: Secret\nmetadata:\n  name: "digital-fortress-data-protection"\n  annotations:\n    helm\.sh\/resource-policy: keep\ntype: Opaque\ndata: \{\}/);
  assert.match(defaults, /name: DataProtection__KeyRing__SecretName\s+value: "digital-fortress-data-protection"/);
  assert.match(defaults, /resourceNames: \["digital-fortress-data-protection"\]\n    verbs: \["get", "update"\]/);

  const scaled = render(['--set', 'replicaCount=2']);
  assert.match(scaled, /replicas: 2/);

  const externalSecret = render([
    '--set', 'dataProtection.existingSecret=team-owned-keyring',
  ]);
  assert.doesNotMatch(externalSecret, /kind: Secret\n/);
  assert.match(externalSecret, /name: DataProtection__KeyRing__SecretName\s+value: "team-owned-keyring"/);
  assert.match(externalSecret, /resourceNames: \["team-owned-keyring"\]\n    verbs: \["get", "update"\]/);

  const disabled = render(['--set', 'dataProtection.enabled=false']);
  assert.doesNotMatch(disabled, /kind: Secret\n|DataProtection__KeyRing__SecretName|kind: Role\nmetadata:\n  name: digital-fortress-dp/);
  assert.throws(
    () => render(['--set', 'replicaCount=2', '--set', 'dataProtection.enabled=false']),
    /replicaCount greater than one requires dataProtection\.enabled/,
  );
  assert.throws(
    () => render(['--set', 'dataProtection.enabled=false', '--set', 'dataProtection.existingSecret=team-owned-keyring']),
    /dataProtection\.existingSecret cannot be set when dataProtection\.enabled is false/,
  );

  const secretTemplate = await readFile(new URL('../../chart/templates/data-protection-secret.yaml', import.meta.url), 'utf8');
  assert.match(secretTemplate, /lookup "v1" "Secret" \.Release\.Namespace/);
});

// @spec K8S-021
test('release-derived Data Protection Secret names stay unique within Kubernetes limits', () => {
  const render = (release) => execFileSync('helm', [
    'template', release, './chart', '--namespace', 'apps',
    '--set', 'oidc.authority=https://identity.example.com',
    '--set', 'oidc.existingSecret=digital-fortress-oidc',
  ], { encoding: 'utf8' });
  const secretName = (manifest) => manifest.match(/kind: Secret\nmetadata:\n  name: "([^"]+)"/)[1];
  const first = secretName(render(`${'a'.repeat(52)}b`));
  const second = secretName(render(`${'a'.repeat(52)}c`));

  assert.notEqual(first, second);
  assert.ok(first.length <= 63);
  assert.ok(second.length <= 63);
});

// @spec DELIVERY-029
test('Android emulator has headroom and each smoke stage waits for a ready device', async () => {
  const workflow = await readFile(new URL('../workflows/android.yaml', import.meta.url), 'utf8');
  const smoke = await readFile(new URL('../../DigitalFortress.Client/scripts/android-smoke.sh', import.meta.url), 'utf8');
  assert.match(workflow, /ram-size: 4096M/);
  assert.match(workflow, /heap-size: 576M/);
  assert.match(smoke, /adb reconnect offline/);
  assert.match(smoke, /sys\.boot_completed/);
  assert.match(smoke, /second < 120/);
  assert.match(smoke, /\nwait_for_device\ncase "\$stage" in\n  install\) install_apk/);
});
