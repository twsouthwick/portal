import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { JOBS, WORKFLOW_JOBS, evaluateGate, parseNameStatus, selectJobs } from './ci-scope.mjs';

const selected = selection => JOBS.filter(job => selection.jobs[job]);
const pr = files => selectJobs({ event: 'pull_request', files });
const client = ['linux-client', 'windows-client', 'android', 'release-info', 'native-linux', 'native-windows'];

// @spec DELIVERY-023
test('pull requests select only the jobs their paths can affect', () => {
  const cases = [
    ['docs-only', ['docs/intent/x.md', 'README.md', 'developer.md', '.github/skills/a/SKILL.md', '.devcontainer/Dockerfile', 'renovate.json'], []],
    ['web-only', ['DigitalFortress.Web/Components/Pages/Home.razor', 'DigitalFortress.Web/ts/index.ts', 'DigitalFortress.Web/package-lock.json'], ['server']],
    ['web project', ['DigitalFortress.Web/DigitalFortress.Web.csproj'], ['server', 'release-checks', 'release-info']],
    ['ServiceDefaults', ['DigitalFortress.ServiceDefaults/Extensions.cs'], ['server']],
    ['server libraries', ['DigitalFortress.Core/SiteInfo.cs', 'DigitalFortress.Kubernetes/KubernetesCatalogWatcher.cs'], ['server']],
    ['shared .NET project', ['DigitalFortress.ServiceDefaults/DigitalFortress.ServiceDefaults.csproj', 'DigitalFortress.slnx'], ['server', 'release-info']],
    ['tests and AppHost', ['DigitalFortress.Web.Tests/FooTests.cs', 'DigitalFortress.Kubernetes.Tests/FooTests.cs', 'DigitalFortress.AppHost/AppHost.cs', 'aspire.config.json'], ['server']],
    ['Native AOT regressions', ['DigitalFortress.AotSmokeTests/Program.cs'], ['server']],
    ['chart-only', ['chart/values.yaml', 'chart/README.md'], ['release-checks']],
    ['client source', ['DigitalFortress.Client/src/main.ts'], client],
    ['client lockfile', ['DigitalFortress.Client/src-tauri/Cargo.lock'], client],
    ['shared UI tests', ['DigitalFortress.Client/tests/client.test.ts'], ['linux-client', 'windows-client', 'android']],
    ['Android adapter', ['DigitalFortress.Client/tests/adapters/android-webview.ts'], ['linux-client', 'windows-client', 'android']],
    ['Linux adapter', ['DigitalFortress.Client/tests/adapters/linux-tauri.ts'], ['linux-client', 'windows-client']],
    ['Linux smoke', ['DigitalFortress.Client/smoke-linux.sh'], ['linux-client', 'windows-client']],
    ['Windows adapter', ['DigitalFortress.Client/tests/adapters/windows-tauri.ts', 'DigitalFortress.Client/smoke-windows.ps1', 'DigitalFortress.Client/setup-webdriver-windows.ps1'], ['windows-client']],
    ['Android smoke script', ['DigitalFortress.Client/scripts/android-smoke.sh'], ['android']],
    ['cross-component', ['DigitalFortress.Web/Program.cs', 'chart/values.yaml', 'DigitalFortress.Client/tests/adapters/windows-tauri.ts'], ['server', 'release-checks', 'windows-client']],
  ];
  for (const [name, files, expected] of cases) {
    const selection = pr(files);
    assert.equal(selection.full, false, name);
    assert.deepEqual(selected(selection), expected, name);
  }
});

// @spec DELIVERY-023 DELIVERY-024
test('renames and deletions classify every affected path', () => {
  const diff = ['R100', 'docs/old.md', 'DigitalFortress.Web/sites/new.md', 'D', 'chart/templates/old.yaml', 'M', 'docs/a.md', ''].join('\0');
  const files = parseNameStatus(diff);
  assert.deepEqual(files, ['docs/old.md', 'DigitalFortress.Web/sites/new.md', 'chart/templates/old.yaml', 'docs/a.md']);
  assert.deepEqual(selected(pr(files)), ['server', 'release-checks']);
  assert.deepEqual(selected(pr(parseNameStatus('R087\0DigitalFortress.Web/x.cs\0renamed/x.cs\0'))), JOBS.filter(job => job !== 'native-android'));
  assert.equal(pr(parseNameStatus('D\0.github/workflows/android.yaml\0')).full, true);
});

// @spec DELIVERY-024
test('workflow, shared configuration, unknown, and undetectable changes run everything', () => {
  for (const file of ['.github/workflows/build.yaml', '.github/scripts/ci-scope.mjs', 'global.json', 'Directory.Build.props', 'Directory.Build.targets', '.gitattributes', '.gitignore', 'new-folder/file.txt', '.github/github-app.yml']) {
    const selection = pr(['docs/a.md', file]);
    assert.equal(selection.full, true, file);
    assert.deepEqual(selected(selection), JOBS.filter(job => job !== 'native-android'), file);
  }
  assert.equal(pr(null).full, true);
  assert.equal(pr([]).full, true);
  assert.throws(() => parseNameStatus('X\0'), /Unexpected diff status/);
});

// @spec DELIVERY-025
test('pushes, tags, and manual runs select every job', () => {
  for (const event of ['push', 'workflow_dispatch', 'merge_group']) {
    const selection = selectJobs({ event, files: ['docs/a.md'] });
    assert.equal(selection.full, true, event);
    assert.equal(selection.jobs['native-android'], event === 'push', event);
    assert.deepEqual(selected(selection).filter(job => job !== 'native-android'), JOBS.filter(job => job !== 'native-android'));
  }
});

// @spec DELIVERY-026
test('aggregate gate rejects failed, cancelled, unexpectedly skipped, and unexpectedly run jobs', () => {
  const jobs = WORKFLOW_JOBS.build;
  assert.equal(jobs['server-image'], 'server');
  const needs = (selection, results) => ({
    changes: { result: 'success', outputs: { selection: JSON.stringify(selection) } },
    ...Object.fromEntries(Object.keys(jobs).map(job => [job, { result: results[job] ?? 'skipped', outputs: {} }])),
  });
  const web = pr(['DigitalFortress.Web/Program.cs']);
  assert.deepEqual(evaluateGate(needs(web, { server: 'success', 'server-image': 'success' }), jobs), []);
  assert.deepEqual(evaluateGate(needs(pr(['docs/a.md']), {}), jobs), []);
  assert.match(evaluateGate(needs(web, {}), jobs).join(), /server was selected but skipped/);
  assert.match(evaluateGate(needs(web, { server: 'failure', 'server-image': 'success' }), jobs).join(), /server failure/);
  assert.match(evaluateGate(needs(web, { server: 'success', 'server-image': 'success', 'linux-client': 'cancelled' }), jobs).join(), /linux-client cancelled/);
  assert.match(evaluateGate(needs(web, { server: 'success', 'server-image': 'success', 'linux-client': 'success' }), jobs).join(), /linux-client ran but was not selected/);
  assert.match(evaluateGate({ ...needs(web, { server: 'success', 'server-image': 'success' }), changes: { result: 'failure', outputs: {} } }, jobs).join(), /change detection failure/);
  assert.match(evaluateGate({ ...needs(web, { server: 'success', 'server-image': 'success' }), extra: { result: 'success' } }, jobs).join(), /extra is not covered/);
  assert.match(evaluateGate({ changes: needs(web, {}).changes }, jobs).join(), /server result is missing/);
});

const workflowFiles = { build: 'build.yaml', android: 'android.yaml', native: 'native-release.yaml' };

// @spec DELIVERY-023 DELIVERY-026 DELIVERY-028
test('verification workflows select jobs and gate them without path filters', async () => {
  for (const [name, file] of Object.entries(workflowFiles)) {
    const workflow = await readFile(new URL(`../workflows/${file}`, import.meta.url), 'utf8');
    assert.doesNotMatch(workflow, /^\s+paths(-ignore)?:/m, file);
    assert.match(workflow, /node \.github\/scripts\/ci-scope\.mjs select/, file);
    assert.match(workflow, /fetch-depth: 0/, file);
    const required = workflow.slice(workflow.indexOf('\n  required:'));
    assert.match(required, /if: always\(\)/, file);
    assert.match(required, /node \.github\/scripts\/ci-scope\.mjs gate/, file);
    assert.match(required, new RegExp(`CI_WORKFLOW: ${name}\\b`), file);
    for (const [job, key] of Object.entries(WORKFLOW_JOBS[name])) {
      assert.match(workflow, new RegExp(`\\n  ${job}:\\n`), `${file} ${job}`);
      assert.match(required, new RegExp(`needs: \\[[^\\]]*\\b${job}\\b`), `${file} ${job}`);
      assert.ok(workflow.includes(`fromJSON(needs.changes.outputs.selection).jobs['${key}']`), `${file} ${job}`);
    }
  }
});

// @spec DELIVERY-027
test('publish requires successful validation and a full selection', async () => {
  const workflow = await readFile(new URL('../workflows/build.yaml', import.meta.url), 'utf8');
  const publish = workflow.slice(workflow.indexOf('\n  publish:'));
  assert.match(publish, /needs: \[changes, server, server-image, release-checks, required\]/);
  assert.match(publish, /fromJSON\(needs\.changes\.outputs\.selection\)\.full/);
  assert.match(publish, /github\.event_name == 'push'/);
  assert.doesNotMatch(publish, /always\(\)/);
});
