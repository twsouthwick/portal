import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

export const JOBS = [
  'server', 'release-checks', 'linux-client', 'windows-client', 'android',
  'release-info', 'native-linux', 'native-windows', 'native-android',
];

// Workflow job IDs gated by each aggregate `required` job, mapped to selection keys.
export const WORKFLOW_JOBS = {
  build: { server: 'server', 'server-image': 'server', 'release-checks': 'release-checks', 'linux-client': 'linux-client', 'windows-client': 'windows-client' },
  android: { android: 'android' },
  native: { 'release-info': 'release-info', linux: 'native-linux', windows: 'native-windows', android: 'native-android' },
};

const ALL = 'all';
const clientTests = ['linux-client', 'windows-client', 'android'];
const clientAll = [...clientTests, 'release-info', 'native-linux', 'native-windows', 'native-android'];
const exact = paths => path => paths.includes(path);
const under = prefix => path => path.startsWith(prefix);

// Evaluated in order; the first matching rule decides a path. Keep in sync with
// docs/intent/build-delivery/build-delivery-design.md.
const RULES = [
  [under('.github/workflows/'), ALL],
  [under('.github/scripts/'), ALL],
  [exact(['global.json', 'Directory.Build.props', 'Directory.Build.targets', '.gitattributes', '.gitignore']), ALL],
  [under('docs/'), []],
  [under('.github/skills/'), []],
  [under('.devcontainer/'), []],
  [under('.vscode/'), []],
  [exact(['README.md', 'developer.md', 'AGENTS.md', 'CLAUDE.md', 'renovate.json']), []],
  [exact(['DigitalFortress.Web/DigitalFortress.Web.csproj']), ['server', 'release-checks', 'release-info']],
  [path => path === 'DigitalFortress.slnx' || (path.endsWith('.csproj') && !path.startsWith('DigitalFortress.Client/')), ['server', 'release-info']],
  [under('DigitalFortress.Web/'), ['server']],
  [under('DigitalFortress.Web.Tests/'), ['server']],
  [under('DigitalFortress.Core/'), ['server']],
  [under('DigitalFortress.Kubernetes/'), ['server']],
  [under('DigitalFortress.Kubernetes.Tests/'), ['server']],
  [under('DigitalFortress.AotSmokeTests/'), ['server']],
  [under('DigitalFortress.ServiceDefaults/'), ['server']],
  [under('DigitalFortress.AppHost/'), ['server']],
  [exact(['aspire.config.json']), ['server']],
  [under('chart/'), ['release-checks']],
  [exact(['DigitalFortress.Client/smoke-windows.ps1', 'DigitalFortress.Client/setup-webdriver-windows.ps1', 'DigitalFortress.Client/tests/adapters/windows-tauri.ts']), ['windows-client']],
  [exact(['DigitalFortress.Client/smoke-linux.sh', 'DigitalFortress.Client/tests/adapters/linux-tauri.ts']), ['linux-client', 'windows-client']],
  [exact(['DigitalFortress.Client/scripts/android-smoke.sh']), ['android', 'native-android']],
  [under('DigitalFortress.Client/tests/'), clientTests],
  [under('DigitalFortress.Client/'), clientAll],
];

export function jobsForPath(path) {
  for (const [matches, jobs] of RULES) if (matches(path)) return jobs;
  return ALL;
}

// Parses `git diff --name-status -z -M` output; renames and copies contribute both paths.
export function parseNameStatus(output) {
  const fields = output.split('\0');
  const files = [];
  for (let i = 0; i < fields.length;) {
    const status = fields[i++];
    if (!status) continue;
    const count = /^[RC]\d*$/.test(status) ? 2 : /^[AMDT]$/.test(status) ? 1 : 0;
    if (!count) throw new Error(`Unexpected diff status: ${status}`);
    const paths = fields.slice(i, i + count);
    if (paths.length !== count || paths.some(path => !path)) throw new Error('Truncated diff output');
    files.push(...paths);
    i += count;
  }
  return files;
}

// @spec DELIVERY-023 DELIVERY-024 DELIVERY-025
export function selectJobs({ event, files }) {
  const isPush = event === 'push';
  const full = event !== 'pull_request' || !Array.isArray(files) || files.length === 0 ||
    files.some(file => jobsForPath(file) === ALL);
  const chosen = new Set(full ? JOBS : files.flatMap(jobsForPath));
  const jobs = Object.fromEntries(JOBS.map(job => [job, chosen.has(job) && (job !== 'native-android' || isPush)]));
  return { full, jobs };
}

// @spec DELIVERY-026
export function evaluateGate(needs, jobs) {
  const errors = [];
  const changes = needs.changes;
  if (changes?.result !== 'success') return [`change detection ${changes?.result ?? 'missing'}`];
  let selection;
  try {
    selection = JSON.parse(changes.outputs.selection);
  } catch {
    return ['change detection produced no selection'];
  }
  for (const job of Object.keys(needs)) {
    if (job !== 'changes' && !(job in jobs)) errors.push(`${job} is not covered by the gate`);
  }
  for (const [job, key] of Object.entries(jobs)) {
    const result = needs[job]?.result;
    const wanted = selection.jobs?.[key];
    if (typeof wanted !== 'boolean') errors.push(`${job} has no selection`);
    else if (!result) errors.push(`${job} result is missing`);
    else if (result === 'failure' || result === 'cancelled') errors.push(`${job} ${result}`);
    else if (wanted && result !== 'success') errors.push(`${job} was selected but ${result}`);
    else if (!wanted && result !== 'skipped') errors.push(`${job} ran but was not selected (${result})`);
  }
  return errors;
}

function changedFiles(base, head) {
  if (!/^[0-9a-f]{40,64}$/.test(base ?? '') || !/^[0-9a-f]{40,64}$/.test(head ?? '')) return null;
  try {
    return parseNameStatus(execFileSync('git', ['diff', '--name-status', '-z', '-M', `${base}...${head}`], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 }));
  } catch (error) {
    console.log(`::warning::Could not compare ${base}...${head}; running every job. ${error.message}`);
    return null;
  }
}

function summarize(lines) {
  console.log(lines.join('\n'));
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, lines.join('\n') + '\n');
}

function main(command) {
  if (command === 'select') {
    const event = process.env.EVENT_NAME;
    const files = event === 'pull_request' ? changedFiles(process.env.BASE_SHA, process.env.HEAD_SHA) : null;
    const selection = selectJobs({ event, files });
    appendFileSync(process.env.GITHUB_OUTPUT, `selection=${JSON.stringify(selection)}\n`);
    summarize([
      `### CI job selection (${selection.full ? 'full' : 'change-aware'})`,
      '',
      ...JOBS.map(job => `- ${selection.jobs[job] ? '✅ run' : '⏭️ skip'} \`${job}\``),
      '',
      files ? `${files.length} changed path(s) classified.` : `Event \`${event}\` or unavailable diff: every job selected.`,
    ]);
  } else if (command === 'gate') {
    const jobs = WORKFLOW_JOBS[process.env.CI_WORKFLOW];
    if (!jobs) throw new Error(`Unknown workflow: ${process.env.CI_WORKFLOW}`);
    const errors = evaluateGate(JSON.parse(process.env.NEEDS), jobs);
    for (const error of errors) console.log(`::error::${error}`);
    if (errors.length) process.exit(1);
    console.log('All selected jobs succeeded and unselected jobs were skipped.');
  } else {
    throw new Error('Usage: ci-scope.mjs select|gate');
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv[2]);
