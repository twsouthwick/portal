import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { readScriptBundle } from './source.ts';
import { runInNewContext } from 'node:vm';
import { it } from 'node:test';

const script = await readScriptBundle('../src/native-host.ts', '../src/main.ts');

function element() {
  const listeners: Record<string, any> = {};
  return {
    dataset: {} as Record<string, string>,
    disabled: false,
    hidden: false,
    textContent: '',
    value: '',
    addEventListener(type: string, listener: unknown) { listeners[type] = listener; },
    dispatch(type: string) { return listeners[type]({ preventDefault() {} }); },
  };
}

type Fake = (...args: any[]) => Promise<unknown>;

interface PageOptions {
  check: Fake;
  save?: Fake;
  connect?: Fake;
  appVersion?: Fake;
  savedVersion?: Fake;
}

async function page({
  check,
  save = async (origin: string) => origin,
  connect = async () => {},
  appVersion = async () => '1.2.3',
  savedVersion = async () => null,
}: PageOptions) {
  const elements = Object.fromEntries([
    'digital-fortress-url-form', 'digital-fortress-url', 'digital-fortress-status', 'digital-fortress-connect',
    'app-version', 'website-version',
  ].map(id => [id, element()]));
  elements['website-version'].hidden = true;

  const invoke = async (command: string, args: any) => {
    if (command === 'saved_digital_fortress_url') return null;
    if (command === 'app_version') return appVersion();
    if (command === 'saved_digital_fortress_version') return savedVersion();
    if (command === 'check_digital_fortress_url') return check(args.input);
    if (command === 'save_digital_fortress_url') return save(args.origin);
    throw new Error(`Unexpected command: ${command}`);
  };
  runInNewContext(script, {
    document: { getElementById: (id: string) => elements[id] },
    window: { __TAURI__: { core: { invoke } }, digitalFortressApp: { showDigitalFortress: connect } },
  });
  await new Promise(resolve => setTimeout(resolve));
  return elements;
}

// @spec CLIENT-011 CLIENT-013 CLIENT-028 CLIENT-071 CLIENT-072
it('checks, saves, and automatically hands off to browser sign-in in order', async () => {
  let resolveCheck!: (value: unknown) => void;
  const checked = new Promise(resolve => { resolveCheck = resolve; });
  const calls: unknown[] = [];
  const elements = await page({
    check: () => { calls.push('check'); return checked; },
    save: async (origin: string) => { calls.push(['save', origin]); return origin; },
    connect: async (origin: string, options: { autoSignIn: boolean }) => { calls.push(['connect', origin, options.autoSignIn]); },
  });
  const input = elements['digital-fortress-url'];
  const status = elements['digital-fortress-status'];

  input.value = 'digital-fortress.example.com';
  const pending = elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(status.dataset.state, 'checking');
  assert.match(status.textContent, /Checking/);
  assert.equal(elements['digital-fortress-connect'].disabled, true);
  assert.equal(input.disabled, false);
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.deepEqual(calls, ['check']);

  resolveCheck({ origin: 'https://digital-fortress.example.com', outcome: { kind: 'signInRequired' } });
  await pending;
  assert.equal(status.dataset.state, 'success');
  assert.match(status.textContent, /Digital Fortress/);
  assert.match(status.textContent, /https:\/\/digital-fortress.example.com/);
  assert.deepEqual(calls, ['check', ['save', 'https://digital-fortress.example.com'], ['connect', 'https://digital-fortress.example.com', true]]);
  assert.equal(input.disabled, false);
  assert.equal(elements['digital-fortress-connect'].disabled, false);

  input.value = 'other.example.com';
  input.dispatch('input');
  assert.equal(status.textContent, '');
});

// @spec CLIENT-012 CLIENT-013 CLIENT-028
it('distinguishes errors and does not restore an outdated result', async () => {
  let resolveCheck!: (value: unknown) => void;
  const checked = new Promise(resolve => { resolveCheck = resolve; });
  const elements = await page({ check: (input: string) => input === 'bad' ? Promise.reject('Invalid address') : checked });
  const input = elements['digital-fortress-url'];
  const status = elements['digital-fortress-status'];

  input.value = 'bad';
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(status.dataset.state, 'error');
  assert.equal(status.textContent, 'Invalid address');

  input.value = 'old.example.com';
  const pending = elements['digital-fortress-url-form'].dispatch('submit');
  input.value = 'new.example.com';
  input.dispatch('input');
  resolveCheck({ origin: 'https://old.example.com', outcome: { kind: 'reachable' } });
  await pending;
  assert.equal(status.textContent, '');
});

// @spec CLIENT-012 CLIENT-028
it('presents an unsuccessful connection check as an error', async () => {
  const elements = await page({
    check: async () => ({ origin: 'https://digital-fortress.example.com', outcome: { kind: 'network' } }),
    save: async () => assert.fail('A failed check must not save'),
    connect: async () => assert.fail('A failed check must not start login'),
  });
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(elements['digital-fortress-status'].dataset.state, 'error');
  assert.match(elements['digital-fortress-status'].textContent, /network connection/);
});

// @spec CLIENT-013 CLIENT-026 CLIENT-071
it('saves and displays the discovered origin, not the entered alias, without another confirmation', async () => {
  const calls: unknown[] = [];
  const elements = await page({
    check: async () => ({ origin: 'https://digital-fortress.example.com', outcome: { kind: 'signInRequired' } }),
    save: async (origin: string) => { calls.push(['save', origin]); return origin; },
    connect: async (origin: string) => { calls.push(['connect', origin]); },
  });
  elements['digital-fortress-url'].value = 'https://alias.example.com';
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.deepEqual(calls, [['save', 'https://digital-fortress.example.com'], ['connect', 'https://digital-fortress.example.com']]);
  assert.equal(elements['digital-fortress-url'].value, 'https://digital-fortress.example.com');
  assert.match(elements['digital-fortress-status'].textContent, /https:\/\/digital-fortress.example.com/);
});

// @spec CLIENT-028 CLIENT-071 CLIENT-072
it('does not save or sign in after an edit invalidates a check, even if a newer check completes first', async () => {
  let resolveOld!: (value: unknown) => void;
  const old = new Promise(resolve => { resolveOld = resolve; });
  const calls: unknown[] = [];
  const elements = await page({
    check: async (input: string) => input === 'old.example.com' ? old : { origin: 'https://new.example.com', outcome: { kind: 'reachable' } },
    save: async (origin: string) => { calls.push(['save', origin]); return origin; },
    connect: async (origin: string) => { calls.push(['connect', origin]); },
  });
  elements['digital-fortress-url'].value = 'old.example.com';
  const pending = elements['digital-fortress-url-form'].dispatch('submit');
  elements['digital-fortress-url'].value = 'new.example.com';
  elements['digital-fortress-url'].dispatch('input');
  await elements['digital-fortress-url-form'].dispatch('submit');
  resolveOld({ origin: 'https://old.example.com', outcome: { kind: 'reachable' } });
  await pending;
  assert.deepEqual(calls, [['save', 'https://new.example.com'], ['connect', 'https://new.example.com']]);
});

// @spec CLIENT-071 CLIENT-072
it('locks editing while saving and handing off, and surfaces save failures without starting login', async () => {
  let rejectSave!: (reason: unknown) => void;
  let resolveConnect!: (value?: unknown) => void;
  const saving = new Promise((resolve, reject) => { rejectSave = reject; });
  const handoff = new Promise(resolve => { resolveConnect = resolve; });
  let signIns = 0;
  let fail = true;
  const elements = await page({
    check: async () => ({ origin: 'https://digital-fortress.example.com', outcome: { kind: 'reachable' } }),
    save: () => fail ? saving : Promise.resolve('https://digital-fortress.example.com'),
    connect: () => { signIns++; return handoff; },
  });
  const form = elements['digital-fortress-url-form'];
  const input = elements['digital-fortress-url'];
  const button = elements['digital-fortress-connect'];
  const pending = form.dispatch('submit');
  await new Promise(resolve => setTimeout(resolve));
  assert.equal(input.disabled, true);
  assert.equal(button.disabled, true);
  await form.dispatch('submit');
  rejectSave(new Error('Could not save address'));
  await pending;
  assert.equal(signIns, 0);
  assert.match(elements['digital-fortress-status'].textContent, /Could not save address/);
  assert.equal(input.disabled, false);
  assert.equal(button.disabled, false);
  fail = false;
  const retry = form.dispatch('submit');
  await new Promise(resolve => setTimeout(resolve));
  assert.equal(signIns, 1);
  assert.equal(input.disabled, true);
  await form.dispatch('submit');
  assert.equal(signIns, 1);
  resolveConnect();
  await retry;
  assert.equal(input.disabled, false);
  assert.equal(button.disabled, false);
});

// @spec CLIENT-024 CLIENT-025 CLIENT-026 CLIENT-028
it('discovery errors are visible and cannot be confirmed', async () => {
  for (const [outcome, message] of [
    [{ kind: 'discoveryInvalid' }, /invalid/],
    [{ kind: 'discoveryTooLarge' }, /8 KiB/],
    [{ kind: 'discoveryResponse', status: 403 }, /HTTP 403/],
  ] as [object, RegExp][]) {
    const elements = await page({
      check: async () => ({ origin: 'https://alias.example.com', outcome }),
    });
    await elements['digital-fortress-url-form'].dispatch('submit');
    assert.equal(elements['digital-fortress-status'].dataset.state, 'error');
    assert.match(elements['digital-fortress-status'].textContent, message);
  }
});

// @spec CLIENT-001 CLIENT-073
it('presents one Connect form without the redundant introduction and save steps', async () => {
  const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
  assert.match(html, /id="digital-fortress-connect"[^>]*>\s*Connect\s*</);
  assert.match(html, /Connect to open sign-in in your browser\./);
  assert.doesNotMatch(html, /digital-fortress-confirm|digital-fortress-save|digital-fortress-saved|class="intro"|digital-fortress-art|class="notice"/);
});

// @spec CLIENT-030 CLIENT-033
it('shows the app version and the saved Digital Fortress website version at startup', async () => {
  const elements = await page({ check: async () => null, savedVersion: async () => '1.4.0' });
  assert.equal(elements['app-version'].textContent, 'App: 1.2.3');
  assert.equal(elements['website-version'].hidden, false);
  assert.equal(elements['website-version'].textContent, 'Website: 1.4.0');
});

// @spec CLIENT-033
it('omits the website version silently when the startup probe fails', async () => {
  const elements = await page({ check: async () => null, savedVersion: async () => { throw new Error('offline'); } });
  assert.equal(elements['website-version'].hidden, true);
  assert.equal(elements['website-version'].textContent, '');
  assert.equal(elements['digital-fortress-status'].textContent, '');
  assert.equal(elements['digital-fortress-status'].dataset.state, undefined);
});

// @spec CLIENT-032
it('shows the checked website version and clears it on edit or a failed check', async () => {
  let outcome: { kind: string } = { kind: 'signInRequired' };
  const elements = await page({
    check: async () => ({ origin: 'https://digital-fortress.example.com', outcome, digitalFortressVersion: '1.5.0' }),
    savedVersion: async () => '1.4.0',
  });
  const website = elements['website-version'];

  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(website.hidden, false);
  assert.equal(website.textContent, 'Website: 1.5.0');

  elements['digital-fortress-url'].dispatch('input');
  assert.equal(website.hidden, true);
  assert.equal(website.textContent, '');

  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(website.textContent, 'Website: 1.5.0');
  outcome = { kind: 'network' };
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(website.hidden, true);
});

// @spec CLIENT-032
it('does not show a website version when a successful check returns none', async () => {
  const elements = await page({
    check: async () => ({ origin: 'https://digital-fortress.example.com', outcome: { kind: 'reachable' }, digitalFortressVersion: null }),
    savedVersion: async () => '1.4.0',
  });
  await elements['digital-fortress-url-form'].dispatch('submit');
  assert.equal(elements['website-version'].hidden, true);
});
