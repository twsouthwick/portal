import assert from 'node:assert/strict';
import { it } from 'node:test';
import { readFile } from 'node:fs/promises';
import { readScript, readScriptBundle } from './source.ts';
import { runInNewContext } from 'node:vm';
import { allSites, appsFor, categoriesForSave, badges, categoryTone, composeSites, connectivityBanner, groupSites, iconClass, isHttpsUrl, isWebUrl, statusLine, usesCategories } from '../src/sites.ts';

const settle = () => new Promise(resolve => setTimeout(resolve));
// Captured resolve/reject callbacks of pending fake host promises.
type Settle = (value?: any) => void;
const site = (id: string, categories: string[] = [], extra: Record<string, unknown> = {}): any => ({ id, name: id, categories, apps: [], ...extra });
const profileView = (value = false, extra: Record<string, unknown> = {}): any => ({
  session: 1, scope: 'account-instance-scope', status: 'upToDate', hideOfflineApps: value,
  isSet: true, canWrite: true, error: null, outcome: null, ...extra,
});

// @spec CLIENT-112 CLIENT-115
it('composes source-qualified personal entries without mutating or granting managed capabilities', () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const managed = [site(id, ['Tools'], { url: 'https://same.test', isAvailable: false })];
  const personal = { [id]: { name: 'Mine', url: 'https://same.test', categories: ['Tools', 'tools'] } };
  const composed = composeSites(managed, personal);
  assert.deepEqual(composed.map(entry => entry.id), [`managed:${id}`, `personal:${id}`]);
  assert.equal(managed[0].id, id);
  assert.equal(composed[1].isAvailable, true);
  assert.deepEqual(composed[1].apps, []);
  assert.deepEqual(badges(composed[1]), ['Personal']);
  assert.deepEqual(groupSites(composed).map(group => [group.category, group.sites.length]), [['Tools', 2], ['tools', 1]]);
  assert.equal(composeSites([], personal).length, 1);
});

// Most tests exercise category navigation with small catalogs, so they default to a saved Categories choice;
// pass `browse: null` to start without a saved Browse sites preference.
interface CatalogPageOptions {
  windowsLineEndings?: boolean;
  homeNetwork?: any;
  waitForStartup?: boolean;
  commands?: Record<string, (args?: any) => any>;
  startDigitalFortress?: boolean;
  nativeHost?: boolean;
  withOnboarding?: boolean;
  storage?: Map<string, string>;
  storageError?: unknown;
  browse?: string | null;
  accountProfile?: { value: boolean; isSet: boolean };
}

async function catalogPage(manifest: any, {
  windowsLineEndings = false, homeNetwork = true, waitForStartup = true,
  commands = {}, startDigitalFortress = true, nativeHost = true, withOnboarding = false,
  storage = new Map(), storageError = null, browse = 'categories', accountProfile = { value: false, isSet: false },
}: CatalogPageOptions = {}) {
  if (browse !== null && !storage.has('browseSites')) storage.set('browseSites', browse);
  let activeElement: any;
  const nodes: any[] = [];
  const listeners: Record<string, any> = {};
  const timers = new Map<number, { callback: () => unknown; delay: number }>();
  const networkRequests: any[] = [];
  const hostListeners: Record<string, any> = {};
  let nextTimer = 0;
  let now = Date.UTC(2026, 0, 1);
  class FakeDate extends Date { static now() { return now; } }
  function element(tag = 'div') {
    const node: any = {
      tag, children: [], dataset: {}, hidden: false, attributes: {}, listeners: {},
      setAttribute(name: string, value: string) {
        this.attributes[name] = value;
        if (name === 'disabled') this.disabled = true;
        if (name.startsWith('data-')) this.dataset[name.slice(5).replace(/-([a-z])/g, (_: string, c: string) => c.toUpperCase())] = value;
      },
      getAttribute(name: string) { return this.attributes[name] ?? null; },
      contains(other: unknown): boolean { return other === this || this.children.some((child: any) => child?.contains?.(other)); },
      addEventListener(name: string, handler: unknown) { this.listeners[name] = handler; },
      append(...children: unknown[]) { this.children.push(...children); },
      replaceChildren(...children: unknown[]) { this.children = []; this.append(...children); },
      focus() { if (!this.disabled) activeElement = this; },
      click() { if (!this.disabled) return this.listeners.click?.({ currentTarget: this }); },
      change(checked: boolean) { if (this.disabled) return; this.checked = checked; return this.listeners.change?.({ currentTarget: this }); },
      get textContent() { return this.text ?? this.children.map((child: any) => typeof child === 'string' ? child : child.textContent).join(''); },
      set textContent(value: string) { this.text = value; this.children = []; },
      querySelectorAll(selector: string) {
        const result: any[] = [];
        const visit = (node: any) => {
          for (const child of node.children) {
            if (typeof child === 'string') continue;
            if (selector.startsWith('.') && child.className?.split(' ').includes(selector.slice(1))) result.push(child);
            visit(child);
          }
        };
        visit(this);
        return result;
      },
      querySelector(selector: string) {
        const match = /^\[data-site-id="(.*)"\]$/.exec(selector);
        return this.querySelectorAll('.site-card').find((card: any) => card.dataset.siteId === match?.[1]);
      },
    };
    nodes.push(node);
    return node;
  }
  const ids = [
    'onboarding-view', 'digital-fortress-view', 'digital-fortress-banner', 'digital-fortress-banner-text', 'digital-fortress-banner-cancel',
    'signin-panel', 'signin-title', 'signin-origin', 'signin-button', 'change-address', 'sites-panel', 'catalog-tabs',
    'manifest-name', 'manifest-description', 'catalog-header-controls', 'refresh-status', 'refresh-button', 'header-signin',
    'signout-button', 'site-groups', 'site-details', 'network-status', 'bootstrap-view', 'digital-fortress-status',
    'hide-offline-apps', 'offline-filter-status', 'offline-filter-retry', 'settings-button', 'settings-panel', 'header-back', 'settings-origin', 'app-chooser',
    'digital-fortress-url-form', 'digital-fortress-url', 'digital-fortress-connect', 'app-version', 'website-version',
    'browse-sites-automatic', 'browse-sites-categories', 'browse-sites-all', 'browse-sites-status',
    'connectivity-banner', 'connectivity-banner-text', 'connectivity-banner-action',
    'personal-sites', 'personal-add', 'personal-status', 'personal-site-list', 'personal-editor', 'personal-title',
    'personal-name', 'personal-url', 'personal-description', 'personal-icon', 'personal-categories',
    'personal-save', 'personal-cancel', 'personal-delete', 'personal-confirm-delete',
    'app-header', 'brand-mark', 'private-mode-label', 'private-mode-status',
  ];
  const elements: Record<string, any> = Object.fromEntries(ids.map(id => {
    const node = element();
    node.id = id;
    return [id, node];
  }));
  const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
  for (const id of ids) {
    const tag = html.match(new RegExp(`<[^>]+id="${id}"[^>]*>`))?.[0];
    elements[id].hidden = /\bhidden\b/.test(tag ?? '');
    if (tag) {
      for (const [, name, value] of tag.matchAll(/([a-z-]+)="([^"]*)"/g)) elements[id].setAttribute(name, value);
    }
  }
  const calls: any[] = [];
  let nextRevision = 0;
  const withRevision = (result: any) => {
    if (!result || typeof result !== 'object') return result;
    if (Number.isSafeInteger(result.revision)) {
      nextRevision = Math.max(nextRevision, result.revision);
      return result;
    }
    return { ...result, revision: ++nextRevision };
  };
  let currentManifest = manifest;
  const entries: unknown[] = [null];
  let entryIndex = 0;
  const history = {
    get state() { return entries[entryIndex]; },
    pushState(state: unknown) { entries.splice(entryIndex + 1); entries.push(state); entryIndex++; },
    replaceState(state: unknown) { entries[entryIndex] = state; },
    go(delta: number) {
      const next = Math.max(0, Math.min(entries.length - 1, entryIndex + delta));
      if (next === entryIndex) return;
      entryIndex = next;
      setTimeout(() => listeners.popstate?.({ state: entries[entryIndex] }));
    },
    back() { this.go(-1); },
  };
  const window: any = {
    history,
    localStorage: {
      getItem(key: string) { if (storageError) throw storageError; return storage.get(key) ?? null; },
      setItem(key: string, value: string) { if (storageError) throw storageError; storage.set(key, value); },
      removeItem(key: string) { if (storageError) throw storageError; storage.delete(key); },
    },
    crypto: { randomUUID: () => '123e4567-e89b-42d3-a456-426614174000' },
    digitalFortressOnboarding: { leave: () => true },
    addEventListener(name: string, handler: any) {
      const previous = listeners[name];
      listeners[name] = previous ? (event: unknown) => { previous(event); handler(event); } : handler;
    },
    setInterval(callback: () => unknown, delay: number) { const id = ++nextTimer; timers.set(id, { callback, delay }); return id; },
    clearInterval(id: number) { timers.delete(id); },
    __TAURI__: { core: { invoke: async (command: string, args?: any) => {
    calls.push({ command, args });
    if (Object.hasOwn(commands, command)) return withRevision(await commands[command](args));
    if (command === 'saved_digital_fortress_url') return null;
    if (command === 'saved_digital_fortress_version') return null;
    if (command === 'app_version') return '1.2.3';
    if (command === 'platform') return 'android';
    if (command === 'sign_out') return withRevision({ status: 'signedOut', manifest: null });
    if (command === 'profile_startup') return withRevision(profileView(accountProfile.value, { isSet: accountProfile.isSet, status: 'stale', canWrite: false }));
    if (command === 'refresh_profile') return withRevision(profileView(accountProfile.value, { isSet: accountProfile.isSet }));
    if (command === 'save_hide_offline_apps') {
      accountProfile.value = args.value;
      accountProfile.isSet = true;
      return withRevision(profileView(accountProfile.value, { outcome: 'saved' }));
    }
    if (command === 'migrate_hide_offline_apps') {
      const outcome = accountProfile.isSet ? 'skipped' : 'imported';
      if (!accountProfile.isSet) accountProfile.value = args.value;
      accountProfile.isSet = true;
      return withRevision(profileView(accountProfile.value, { outcome }));
    }
    if (command === 'launch_site_app' || command === 'open_site_in_browser') return undefined;
    if (command === 'open_site_in_app') return undefined;
    if (command === 'get_embedded_tabs') return { tabs: [], selectedId: null };
    if (command === 'set_private_mode') return withRevision({ privateMode: args.enabled });
    if (command === 'finish_private_preview') return undefined;
    if (command === 'close_all_embedded_tabs') return undefined;
    if (command === 'home_network_status') {
      networkRequests.push(args);
      if (homeNetwork instanceof Error) throw homeNetwork;
      return typeof homeNetwork === 'function' ? homeNetwork(args) : homeNetwork;
    }
    if (command === 'session_startup' || command === 'refresh_manifest') {
      return withRevision({ status: 'upToDate', manifest: currentManifest });
    }
    throw new Error(`Unexpected command: ${command}`);
  } }, event: { listen: async (name: string, handler: unknown) => { hostListeners[name] = handler; return () => {}; } } } };
  if (!nativeHost) delete window.__TAURI__;
  const source = await readScript('../src/digital-fortress.ts');
  const helper = await readScriptBundle(
    '../src/native-host.ts',
    '../src/dom.ts',
    '../src/catalog-focus.ts',
    '../src/catalog-navigation.ts',
    '../src/profile-controller.ts',
    '../src/catalog-renderer.ts',
    '../src/open-tabs.ts',
  );
  const script = helper + '\n' + (windowsLineEndings ? source.replace(/\r?\n/g, '\r\n') : source).replace(/^import .*;\r?\n/gm, '');
  const document = {
    hidden: false,
    get activeElement() { return activeElement; },
    getElementById: (id: string) => elements[id] ?? nodes.find(node => node.attributes.id === id),
    createElement: element,
    addEventListener(name: string, handler: any) {
      const previous = listeners[`document:${name}`];
      listeners[`document:${name}`] = previous ? (event: unknown) => { previous(event); return handler(event); } : handler;
    },
  };
  runInNewContext(script, {
    allSites, appsFor, categoriesForSave, badges, categoryTone, composeSites, connectivityBanner, groupSites, iconClass, isHttpsUrl, isWebUrl, statusLine, usesCategories,
    marked: { parse: (markdown: string) => markdown },
    DOMPurify: { sanitize: (html: string) => html },
    URL,
    Date: FakeDate,
    CSS: { escape: (value: string) => value },
    document,
    window,
  });
  const page_click = async (node: any) => { await node.click(); await settle(); };
  if (withOnboarding) {
    const onboarding = await readScriptBundle('../src/native-host.ts', '../src/main.ts');
    runInNewContext(onboarding, { document, window });
  }
  await settle();
  const startup = startDigitalFortress ? window.digitalFortressApp.showDigitalFortress('https://digital-fortress.example') : undefined;
  if (waitForStartup) await startup;
  return {
    elements, nodes, calls, startup, storage, showDigitalFortress: window.digitalFortressApp.showDigitalFortress,
    get activeElement() { return activeElement; },
    setManifest(value: unknown) { currentManifest = value; },
    setCommand(name: string, handler: (args?: any) => any) { commands[name] = handler; },
    setHomeNetwork(value: unknown) { homeNetwork = value; },
    async emit(name: string, payload?: unknown) { hostListeners[name]?.({ payload }); await settle(); },
    get networkRequests() { return networkRequests; },
    get timers() { return new Map([...timers].filter(([, timer]) => timer.delay === 10_000)); },
    async tickNetwork() { await Promise.all([...timers.values()].map(timer => timer.callback())); },
    async focus() { await listeners.focus?.(); },
    async advance(ms: number) { now += ms; await settle(); },
    async key(event: Record<string, unknown>) { await listeners['document:keydown']?.({ preventDefault() {}, ...event }); await settle(); },
    async fire(name: string) { await listeners[`document:${name}`]?.({}); await settle(); },
    async tapBrand(times = 5) { for (let i = 0; i < times; i++) { await page_click(elements['brand-mark']); } },
    async foreground() { document.hidden = false; await listeners['document:visibilitychange']?.(); },
    /** Mirrors the Android host: pops WebView history when possible, otherwise reports an app exit. */
    async platformBack() {
      await settle();
      if (entryIndex === 0) return false;
      history.back();
      await settle();
      return true;
    },
  };
}

// @spec CLIENT-126 CLIENT-128 CLIENT-129 CLIENT-134
it('switches and closes source-qualified open tabs from the catalog without confirmation', async () => {
  let tabs = [{ id: 'managed:media', siteName: '<Media>' }, { id: 'personal:media', siteName: 'Personal' }];
  let selectedId = 'managed:media';
  const page = await catalogPage({ sites: [site('media', ['Media'])] }, { commands: {
    get_embedded_tabs: () => ({ tabs, selectedId }),
    select_embedded_tab: ({ siteId }) => { selectedId = siteId; },
    close_embedded_tab: ({ siteId }) => { tabs = tabs.filter(tab => tab.id !== siteId); },
    close_all_embedded_tabs: () => { tabs = []; selectedId = ''; },
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  assert.equal(root.hidden, false);
  assert.equal(root.children[0].attributes['aria-label'], 'Open tabs (2)');
  assert.equal(root.children[0].textContent, '');
  assert.equal(root.children[0].children[0].className, 'open-tabs-icon');
  assert.equal(root.children[1].hidden, true);
  await root.children[0].click();
  const strip = root.children[1].children[1];
  assert.equal(strip.children[0].children[0].textContent, '<Media>');
  assert.equal(strip.children[0].children[1].attributes['aria-label'], 'Close <Media>');
  strip.children[1].children[0].focus();
  await strip.children[1].children[0].click();
  assert.equal(selectedId, 'personal:media');
  assert.equal(root.children[1].hidden, true);
  await root.children[0].click();
  root.children[1].children[1].children[0].children[1].focus();
  await root.children[1].children[1].children[0].children[1].click();
  assert.deepEqual(tabs.map(tab => tab.id), ['personal:media']);
  assert.equal(root.children[1].hidden, false);
  assert.equal(page.activeElement, root.children[1].children[1].children[0].children[1]);
  await root.children[1].children[2].click();
  assert.equal(root.hidden, true);
  assert.equal(page.activeElement, page.elements['settings-button']);
  assert.equal(page.calls.filter(call => call.command === 'close_all_embedded_tabs').length, 1);
});

// @spec CLIENT-145 CLIENT-134 CLIENT-127
it('opens the catalog tab overview for the Android viewer and returns to the website on dismissal', async () => {
  const tabs = [{ id: 'managed:a', siteName: 'A' }, { id: 'managed:b', siteName: 'B' }];
  let selectedId = 'managed:b';
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs, selectedId, viewerVisible: false }),
    select_embedded_tab: ({ siteId }) => { selectedId = siteId; },
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  const selects = () => page.calls.filter(call => call.command === 'select_embedded_tab').map(call => call.args.siteId);
  const catalogButton = () => root.children[1].children.find((child: any) => child.getAttribute?.('data-tab-action') === 'catalog');

  await page.emit('tab-overview-requested');
  assert.equal(root.children[1].hidden, false);
  assert.ok(catalogButton(), 'the viewer-opened overview offers Catalog');
  assert.equal(await page.platformBack(), true);
  await page.tickNetwork();
  assert.equal(root.children[1].hidden, true);
  assert.deepEqual(selects(), ['managed:b']);

  await page.emit('tab-overview-requested');
  await catalogButton().click();
  await page.advance(0);
  await page.tickNetwork();
  assert.equal(root.children[1].hidden, true);
  assert.deepEqual(selects(), ['managed:b'], 'Catalog keeps the catalog shown');
  assert.equal(page.calls.some(call => call.command === 'embedded_site_catalog'), false);

  await page.emit('tab-overview-requested');
  await root.children[1].children[1].children[0].children[0].click();
  await page.advance(0);
  await page.tickNetwork();
  assert.deepEqual(selects(), ['managed:b', 'managed:a'], 'selecting a tab does not reselect the previous one');

  await root.children[0].click();
  assert.equal(catalogButton(), undefined, 'the catalog-opened overview has no Catalog action');
  await root.children[1].children[0].click();
  await page.advance(0);
  await page.tickNetwork();
  assert.deepEqual(selects(), ['managed:b', 'managed:a'], 'dismissing a catalog-opened overview stays on the catalog');
});

// @spec CLIENT-134
it('dismisses the tab overview with platform Back without selecting or closing a tab', async () => {
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:a', siteName: 'A' }], selectedId: 'managed:a' }),
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  await root.children[0].click();
  assert.equal(root.children[1].hidden, false);
  assert.equal(await page.platformBack(), true);
  assert.equal(root.children[1].hidden, true);
  assert.equal(page.activeElement, root.children[0]);
  assert.equal(page.calls.some(call => /^(select|close)_.*tab/.test(call.command)), false);
});

// @spec CLIENT-048 CLIENT-049 CLIENT-080 CLIENT-134
it('removes stale details and overview history together when a live update removes the site', async () => {
  const page = await catalogPage({ sites: [site('photos', ['media']), site('films', ['media'])] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:photos', siteName: 'Photos' }], selectedId: 'managed:photos' }),
  } });
  await page.tickNetwork();
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  const root = page.elements['catalog-tabs'];
  await root.children[0].click();
  await page.emit('session-view', { revision: 100, status: 'upToDate', manifest: { sites: [site('films', ['media'])] } });
  assert.equal(page.elements['site-details'].hidden, true);
  assert.equal(root.children[1].hidden, true);
  assert.equal(await page.platformBack(), true);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(groups.querySelectorAll('.category-card')[0].dataset.category, 'media');
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-130 CLIENT-133
it('reports failed tab persistence and offers an explicit retry without losing open tabs', async () => {
  let warning: string | null = 'Open tabs were not saved for restart.';
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:media', siteName: 'Media' }], selectedId: 'managed:media', warning }),
    save_embedded_tabs: () => { warning = null; },
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  assert.match(root.textContent, /not saved/);
  await root.children[0].click();
  root.children[1].children[4].focus();
  await root.children[1].children[4].click();
  assert.doesNotMatch(root.textContent, /not saved/);
  assert.equal(root.children[1].children[1].children.length, 1);
  assert.equal(page.activeElement, root.children[1].children[1].children[0].children[0]);
});

// @spec CLIENT-126
it('does not steal keyboard focus outside the tab overview when its snapshot changes', async () => {
  let selectedId = 'managed:a';
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:a', siteName: 'A' }, { id: 'managed:b', siteName: 'B' }], selectedId }),
  } });
  await page.tickNetwork();
  page.elements['settings-button'].focus();
  selectedId = 'managed:b';
  await page.tickNetwork();
  assert.equal(page.activeElement, page.elements['settings-button']);
});

// @spec CLIENT-129 CLIENT-130
it('offers Close all to discard unreadable saved tabs even with no live tabs', async () => {
  let warning: string | null = 'Saved website tabs could not be read. Close all discards the saved list.';
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [], selectedId: null, warning }),
    close_all_embedded_tabs: () => { warning = null; },
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  await root.children[0].click();
  assert.equal(root.children[1].children[2].disabled, false);
  await root.children[1].children[2].click();
  assert.ok(page.calls.some(call => call.command === 'close_all_embedded_tabs'));
  assert.equal(root.hidden, true);
});

// @spec CLIENT-131 CLIENT-133 CLIENT-139
it('keeps a restoration retry visible after a successful save, even with hidden tabs', async () => {
  const page = await catalogPage({ sites: [] }, { commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:a', siteName: 'A' }], selectedId: 'managed:a', restorationPending: true, hiddenTabs: true, warning: null }),
    restore_embedded_tabs: () => undefined,
  } });
  await page.tickNetwork();
  const root = page.elements['catalog-tabs'];
  await root.children[0].click();
  const retry = root.children[1].children.find((child: any) => child.textContent === 'Retry restoring tabs');
  assert.ok(retry);
  await retry.click();
  assert.ok(page.calls.some(call => call.command === 'restore_embedded_tabs'));
  assert.ok(!page.calls.some(call => call.command === 'close_all_embedded_tabs'));
});

// @spec CLIENT-113 CLIENT-114 CLIENT-115 CLIENT-116
it('keeps personal add reachable with no catalog and preserves a failed draft through refresh', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const fields = { name: 'My site', url: 'https://personal.test', categories: ['Tools'] };
  let sites: Record<string, any> = {};
  const loaded = () => profileView(false, { sites });
  const page = await catalogPage(null, { browse: 'all', commands: {
    profile_startup: loaded, refresh_profile: loaded,
    save_personal_site: args => {
      if (!sites[id]) return profileView(false, { sites, error: 'Conflict. Review and retry.', outcome: 'conflict' });
      sites = {};
      return profileView(false, { sites, outcome: 'saved' });
    },
  } });
  const { elements } = page;
  assert.equal(elements['personal-add'].hidden, false);
  assert.equal(elements['personal-add'].disabled, false);
  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = fields.name;
  elements['personal-url'].value = fields.url;
  elements['personal-categories'].value = 'Tools';
  await elements['personal-save'].click();
  assert.equal(elements['personal-editor'].hidden, false);
  assert.match(elements['personal-status'].textContent, /Unsaved/);
  assert.equal(elements['personal-name'].value, fields.name);
  sites = { [id]: fields };
  await elements['refresh-button'].click();
  assert.equal(elements['personal-name'].value, fields.name);
  assert.equal(elements['personal-editor'].hidden, false);
  await elements['personal-cancel'].click();
  assert.match(elements['site-groups'].textContent, /My site/);
  const details = elements['site-groups'].querySelectorAll('.site-details-action')[0];
  await details.click();
  await elements['site-details'].querySelectorAll('.details-open')[0].click();
  assert.equal(page.calls.at(-1).command, 'open_site_in_browser');
  assert.equal(page.calls.at(-1).args.siteId, `personal:${id}`);
  await elements['personal-site-list'].querySelectorAll('.personal-delete-action')[0].click();
  assert.equal(page.calls.filter(call => call.command === 'save_personal_site').length, 1);
  await elements['personal-confirm-delete'].click();
  assert.equal(elements['personal-delete'].hidden, true);
  assert.equal(page.calls.at(-1).args.id, id);
  assert.equal(page.calls.at(-1).args.fields, null);
});

// @spec CLIENT-110 CLIENT-114 CLIENT-115
it('shows personal-only stale data read-only and discards a draft on account change', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Cached', url: 'http://personal.test' } };
  let profile = profileView(false, { sites });
  const page = await catalogPage(null, { browse: 'all', commands: {
    profile_startup: () => profile, refresh_profile: () => profile,
    session_startup: () => ({ status: 'offline', manifest: null }),
  } });
  await page.elements['settings-button'].click();
  await page.elements['personal-add'].click();
  page.elements['personal-name'].value = 'Unsaved';
  profile = profileView(false, { sites, status: 'stale', canWrite: false });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['personal-save'].disabled, true);
  assert.equal(page.elements['personal-name'].value, 'Unsaved');
  assert.match(page.elements['site-groups'].textContent, /Cached/);
  profile = profileView(false, { scope: 'different-account', sites: {} });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['personal-editor'].hidden, true);
  assert.equal(page.elements['personal-name'].value, '');
  assert.doesNotMatch(page.elements['site-groups'].textContent, /Cached/);
});

// @spec CLIENT-113 CLIENT-114 CLIENT-115
it('shares successful personal-site saves and edits with the profile and keeps them during catalog failure', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  let sites: Record<string, any> = {};
  const loaded = () => profileView(true, { sites });
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: loaded, refresh_profile: loaded,
    save_personal_site: args => {
      sites = { [args.id ?? id]: args.fields };
      return profileView(true, { sites, outcome: 'saved' });
    },
  } });
  const { elements } = page;
  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = 'Saved personal';
  elements['personal-url'].value = 'https://personal.test';
  elements['personal-description'].value = '<script>inert text</script>';
  elements['personal-icon'].value = 'bi bi-house';
  elements['personal-categories'].value = 'Tools, Family';
  await elements['personal-save'].click();
  assert.equal(elements['personal-editor'].hidden, true);
  assert.equal(elements['hide-offline-apps'].checked, true);
  assert.match(elements['site-groups'].textContent, /Saved personal/);
  assert.equal(page.calls.at(-1).args.fields.icon, 'bi bi-house');
  assert.deepEqual([...page.calls.at(-1).args.fields.categories], ['Tools', 'Family']);
  await page.emit('session-view', { revision: 1000, status: 'unavailable', manifest: null });
  assert.doesNotMatch(elements['site-groups'].textContent, /managed/);
  assert.match(elements['site-groups'].textContent, /Saved personal/);
  await elements['site-groups'].querySelectorAll('.site-details-action')[0].click();
  assert.equal(elements['site-details'].querySelectorAll('.personal-edit-action').length, 0);
  assert.equal(elements['site-details'].querySelectorAll('.personal-delete-action').length, 0);
  await elements['settings-button'].click();
  assert.equal(elements['personal-site-list'].querySelectorAll('.personal-edit-action').length, 1);
  assert.equal(elements['personal-site-list'].querySelectorAll('.personal-delete-action').length, 1);
  await elements['personal-site-list'].querySelectorAll('.personal-edit-action')[0].click();
  assert.equal(elements['personal-name'].value, 'Saved personal');
  assert.equal(elements['personal-categories'].value, 'Tools, Family');
  elements['personal-name'].value = 'Edited personal';
  elements['personal-description'].value = '';
  await elements['personal-save'].click();
  assert.equal(page.calls.at(-1).args.id, id);
  assert.equal(Object.hasOwn(page.calls.at(-1).args.fields, 'description'), false);
  assert.match(elements['site-groups'].textContent, /Edited personal/);
});

// @spec CLIENT-121
it('applies pushed profile views in place while keeping same-scope drafts and ignoring older revisions', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const other = '223e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Mine', url: 'https://mine.test' } };
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites }), refresh_profile: () => profileView(false, { sites }),
  } });
  const { elements } = page;
  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = 'Draft';
  elements['personal-url'].value = 'https://draft.test';
  await page.emit('profile-view', profileView(true, { revision: 1000, sites: {
    ...sites, [other]: { name: 'From another device', url: 'https://other.test' },
  } }));
  assert.equal(elements['hide-offline-apps'].checked, true);
  assert.match(elements['site-groups'].textContent, /From another device/);
  assert.equal(elements['personal-editor'].hidden, false);
  assert.equal(elements['personal-name'].value, 'Draft');
  assert.equal(elements['personal-url'].value, 'https://draft.test');
  assert.match(elements['personal-status'].textContent, /Unsaved/);

  await page.emit('profile-view', profileView(false, { revision: 999, sites: {} }));
  assert.equal(elements['hide-offline-apps'].checked, true);
  assert.match(elements['site-groups'].textContent, /From another device/);

  // A view queued by a replaced session is rejected even with a newer revision.
  await page.emit('profile-view', profileView(false, { revision: 2000, session: 2, sites: {} }));
  await page.emit('profile-view', profileView(false, { revision: 2001, session: undefined, sites: {} }));
  assert.equal(elements['hide-offline-apps'].checked, true);
  assert.match(elements['site-groups'].textContent, /From another device/);
});

// @spec CLIENT-121
it('keeps applying pushed profile views after a session-less failed save response', async () => {
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites: {} }), refresh_profile: () => profileView(false, { sites: {} }),
    save_hide_offline_apps: () => profileView(false, { session: undefined, scope: undefined, status: 'failed',
      canWrite: false, outcome: 'failed', error: 'The account profile changed or is not connected.', sites: {} }),
  } });
  const { elements } = page;
  await elements['hide-offline-apps'].change(true);
  await settle();
  await page.emit('profile-view', profileView(true, { revision: 1000, sites: {
    '123e4567-e89b-42d3-a456-426614174000': { name: 'Recovered', url: 'https://recovered.test' },
  } }));
  assert.match(elements['site-groups'].textContent, /Recovered/);
  assert.equal(elements['personal-add'].disabled, false);
});

// @spec CLIENT-121
it('closes details for a personal site removed by a pushed profile view', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Mine', url: 'https://mine.test' } };
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites }), refresh_profile: () => profileView(false, { sites }),
  } });
  const { elements } = page;
  await elements['site-groups'].querySelectorAll('.site-details-action')
    .find((entry: any) => entry.dataset.siteId === `personal:${id}`).click();
  assert.equal(elements['site-details'].hidden, false);
  await page.emit('profile-view', profileView(false, { revision: 1000, sites: {} }));
  assert.equal(elements['site-details'].hidden, true);
  assert.doesNotMatch(elements['site-groups'].textContent, /Mine/);
  assert.match(elements['site-groups'].textContent, /managed/);
});

// @spec CLIENT-119 CLIENT-121
it('identifies a reconnecting profile connection in Settings', async () => {
  const page = await catalogPage({ sites: [site('managed')] });
  const status = page.elements['offline-filter-status'];
  await page.emit('profile-connection', 'reconnecting');
  assert.equal(status.hidden, false);
  assert.match(status.textContent, /may not update automatically/);
  await page.emit('profile-connection', 'connected');
  assert.doesNotMatch(status.textContent, /may not update automatically/);
  await page.emit('profile-connection', 'reconnecting');
  await page.elements['signout-button'].click();
  await page.emit('profile-view', profileView(true, { revision: 1000 }));
  assert.equal(page.elements['signin-panel'].hidden, false);
  assert.doesNotMatch(status.textContent, /may not update automatically/);
  assert.equal(page.elements['hide-offline-apps'].checked, false);
});

// @spec CLIENT-121
it('clears confirmed save drafts even when a pushed view supersedes the response', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  let finishPreference!: Settle;
  let finishSite!: Settle;
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites: {} }), refresh_profile: () => profileView(false, { sites: {} }),
    save_hide_offline_apps: () => new Promise(resolve => { finishPreference = resolve; }),
    save_personal_site: () => new Promise(resolve => { finishSite = resolve; }),
  } });
  const { elements } = page;
  const savingPreference = elements['hide-offline-apps'].change(true);
  await settle();
  await page.emit('profile-view', profileView(true, { revision: 1000, sites: {} }));
  finishPreference(profileView(true, { outcome: 'saved', sites: {} }));
  await savingPreference;
  await settle();
  assert.doesNotMatch(elements['offline-filter-status'].textContent, /Unsaved/);
  assert.equal(elements['hide-offline-apps'].checked, true);

  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = 'Mine';
  elements['personal-url'].value = 'https://mine.test';
  const savingSite = elements['personal-save'].click();
  await settle();
  const sites = { [id]: { name: 'Mine', url: 'https://mine.test' } };
  await page.emit('profile-view', profileView(true, { revision: 1001, sites }));
  finishSite(profileView(true, { outcome: 'saved', sites }));
  await savingSite;
  await settle();
  assert.equal(elements['personal-editor'].hidden, true);
  assert.doesNotMatch(elements['personal-status'].textContent, /Unsaved/);
  assert.match(elements['site-groups'].textContent, /Mine/);
});

// @spec CLIENT-121
it('saves an edited personal site against the version it started from and retries explicitly after a conflict', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const original = { name: 'Mine', url: 'https://mine.test' };
  const pushed = { name: 'Mine', url: 'https://moved.test' };
  let conflicted = false;
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites: { [id]: original } }),
    refresh_profile: () => profileView(false, { sites: { [id]: original } }),
    save_personal_site: ({ expected, fields }) => {
      if (JSON.stringify(expected) !== JSON.stringify(pushed)) {
        conflicted = true;
        return profileView(false, { sites: { [id]: pushed }, outcome: 'conflict', error: 'This personal site changed in another session.' });
      }
      return profileView(false, { sites: { [id]: fields }, outcome: 'saved' });
    },
  } });
  const { elements } = page;
  await elements['site-groups'].querySelectorAll('.site-details-action')
    .find((entry: any) => entry.dataset.siteId === `personal:${id}`).click();
  await elements['settings-button'].click();
  await elements['personal-site-list'].querySelectorAll('.personal-edit-action')[0].click();
  elements['personal-name'].value = 'Renamed';
  await page.emit('profile-view', profileView(false, { revision: 1000, sites: { [id]: pushed } }));
  await elements['personal-save'].click();
  const saves = page.calls.filter(call => call.command === 'save_personal_site');
  assert.deepEqual(saves[0].args.expected, original);
  assert.ok(conflicted);
  assert.equal(elements['personal-editor'].hidden, false);
  assert.equal(elements['personal-name'].value, 'Renamed');
  assert.match(elements['personal-status'].textContent, /changed in another session/);

  await elements['personal-save'].click();
  assert.deepEqual(page.calls.filter(call => call.command === 'save_personal_site')[1].args.expected, pushed);
  assert.equal(elements['personal-editor'].hidden, true);
});

// @spec CLIENT-108 CLIENT-121
it('shows a failed save outcome even when a pushed view supersedes the response', async () => {
  let finishPreference!: Settle;
  let finishSite!: Settle;
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites: {} }), refresh_profile: () => profileView(false, { sites: {} }),
    save_hide_offline_apps: () => new Promise(resolve => { finishPreference = resolve; }),
    save_personal_site: () => new Promise(resolve => { finishSite = resolve; }),
  } });
  const { elements } = page;
  const savingPreference = elements['hide-offline-apps'].change(true);
  await settle();
  await page.emit('profile-view', profileView(false, { revision: 1000, sites: {} }));
  finishPreference(profileView(false, { outcome: 'conflict', error: 'Preference conflict. Review and retry.', sites: {} }));
  await savingPreference;
  await settle();
  assert.match(elements['offline-filter-status'].textContent, /Unsaved/);
  assert.match(elements['offline-filter-status'].textContent, /Preference conflict/);

  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = 'Mine';
  elements['personal-url'].value = 'https://mine.test';
  const savingSite = elements['personal-save'].click();
  await settle();
  await page.emit('profile-view', profileView(false, { revision: 1001, sites: {} }));
  finishSite(profileView(false, { outcome: 'failed', error: 'The server rejected the profile fields.', sites: {} }));
  await savingSite;
  await settle();
  assert.equal(elements['personal-editor'].hidden, false);
  assert.match(elements['personal-status'].textContent, /server rejected the profile fields/);
});

// @spec CLIENT-121
it('keeps an accepted failed save outcome with its draft after later pushed views', async () => {
  const count = (text: string, pattern: string | RegExp) => text.split(pattern).length - 1;
  const page = await catalogPage({ sites: [site('managed')] }, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites: {} }), refresh_profile: () => profileView(false, { sites: {} }),
    save_hide_offline_apps: () => profileView(false, { outcome: 'conflict', error: 'Preference conflict.', sites: {} }),
    save_personal_site: () => profileView(false, { outcome: 'failed', error: 'Fields rejected.', sites: {} }),
  } });
  const { elements } = page;
  await elements['hide-offline-apps'].change(true);
  await elements['settings-button'].click();
  await elements['personal-add'].click();
  elements['personal-name'].value = 'Mine';
  elements['personal-url'].value = 'https://mine.test';
  await elements['personal-save'].click();
  await settle();
  assert.equal(count(elements['offline-filter-status'].textContent, 'Preference conflict.'), 1);
  assert.equal(count(elements['personal-status'].textContent, 'Fields rejected.'), 1);

  await page.emit('profile-view', profileView(false, { revision: 1000, sites: {} }));
  assert.match(elements['offline-filter-status'].textContent, /Unsaved/);
  assert.equal(count(elements['offline-filter-status'].textContent, 'Preference conflict.'), 1);
  assert.equal(elements['personal-editor'].hidden, false);
  assert.equal(count(elements['personal-status'].textContent, 'Fields rejected.'), 1);
});

// @spec CLIENT-108 CLIENT-114
it('rejects a late personal-site save after sign-out without restoring the old account', async () => {
  let finishSave!: Settle;
  const page = await catalogPage(null, { commands: {
    save_personal_site: () => new Promise(resolve => { finishSave = resolve; }),
  } });
  await page.elements['settings-button'].click();
  await page.elements['personal-add'].click();
  page.elements['personal-name'].value = 'Old account';
  page.elements['personal-url'].value = 'https://old.test';
  const saving = page.elements['personal-save'].click();
  await page.elements['signout-button'].click();
  finishSave(profileView(false, { outcome: 'saved', sites: {
    '123e4567-e89b-42d3-a456-426614174000': { name: 'Old account', url: 'https://old.test' },
  } }));
  await saving;
  assert.equal(page.elements['signin-panel'].hidden, false);
  assert.equal(page.elements['personal-editor'].hidden, true);
  assert.equal(page.elements['personal-name'].value, '');
  assert.equal(page.elements['sites-panel'].hidden, true);
});

// @spec CLIENT-109 CLIENT-114
it('offers sign-in for profile authentication failures and keeps same-account input after reauthentication', async () => {
  let profile = profileView(false);
  const page = await catalogPage({ sites: [] }, { commands: {
    profile_startup: () => profile, refresh_profile: () => profile,
    sign_in: () => ({ status: 'upToDate', manifest: { sites: [] } }),
  } });
  await page.elements['settings-button'].click();
  await page.elements['personal-add'].click();
  page.elements['personal-name'].value = 'Keep this draft';
  profile = profileView(false, { status: 'signInRequired', canWrite: false, error: 'Sign in again.' });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['header-signin'].hidden, false);
  profile = profileView(false);
  await page.elements['header-signin'].click();
  assert.equal(page.elements['personal-editor'].hidden, false);
  assert.equal(page.elements['personal-name'].value, 'Keep this draft');
});

// @spec CLIENT-114
it('discards a draft after reauthentication when the account cannot be confirmed', async () => {
  let profile = profileView(false);
  const page = await catalogPage({ sites: [] }, { commands: {
    profile_startup: () => profile, refresh_profile: () => profile,
    sign_in: () => ({ status: 'upToDate', manifest: { sites: [] } }),
  } });
  await page.elements['settings-button'].click();
  await page.elements['personal-add'].click();
  page.elements['personal-name'].value = 'Previous account';
  profile = profileView(false, { scope: null, status: 'failed', canWrite: false, error: 'HTTP 503' });
  await page.elements['header-signin'].click();
  assert.equal(page.elements['personal-editor'].hidden, true);
  assert.equal(page.elements['personal-name'].value, '');
});

// @spec CLIENT-113 CLIENT-114
it('keeps a failed draft until the user cancels and preserves comma-containing categories', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Lunch', url: 'https://lunch.test', categories: ['Food, Drinks'] } };
  let outcome = 'conflict';
  const page = await catalogPage(null, { browse: 'all', commands: {
    profile_startup: () => profileView(false, { sites }), refresh_profile: () => profileView(false, { sites }),
    save_personal_site: () => profileView(false, { sites, outcome }),
  } });
  const { elements } = page;
  await elements['site-groups'].querySelectorAll('.site-details-action')[0].click();
  await elements['settings-button'].click();
  await elements['personal-site-list'].querySelectorAll('.personal-edit-action')[0].click();
  elements['personal-name'].value = 'Dinner';
  await elements['personal-save'].click();
  assert.equal(page.calls.at(-1).args.fields.categories[0], 'Food, Drinks');
  assert.equal(elements['personal-add'].disabled, true);
  await elements['site-groups'].querySelectorAll('.site-details-action')[0].click();
  assert.equal(elements['personal-site-list'].querySelectorAll('.personal-edit-action')[0].disabled, true);
  assert.equal(elements['personal-site-list'].querySelectorAll('.personal-delete-action')[0].disabled, true);
  assert.equal(elements['personal-name'].value, 'Dinner');
  await elements['personal-cancel'].click();
  assert.equal(elements['personal-add'].disabled, false);
});

// @spec CLIENT-030 CLIENT-040 CLIENT-074 CLIENT-077 CLIENT-085 CLIENT-086 CLIENT-094 CLIENT-122
it('keeps the name, Sign in, and Settings gear in the header and the other controls in Settings', async () => {
  const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
  const header = html.match(/<header\b[^>]*class="app-header"[^>]*>([\s\S]*?)<\/header>/);
  assert.ok(header, 'shared header is present');
  for (const id of ['manifest-name', 'manifest-description', 'header-signin', 'settings-button']) {
    assert.match(header[1], new RegExp(`id="${id}"`));
  }
  assert.match(header[1], /<button\b(?=[^>]*id="settings-button")(?=[^>]*aria-label="Settings")[^>]*>\s*<i class="bi bi-gear"/);
  for (const id of ['refresh-status', 'refresh-button', 'signout-button', 'hide-offline-apps', 'browse-sites-automatic', 'app-version', 'website-version']) {
    assert.doesNotMatch(header[1], new RegExp(`id="${id}"`));
  }
  const settings = html.match(/<section id="settings-panel"[^>]*>([\s\S]*?)<\/section>\s*<\/main>/);
  assert.ok(settings, 'settings page is present');
  const order = ['settings-origin', 'refresh-status', 'refresh-button', 'hide-offline-apps',
    'browse-sites-automatic', 'browse-sites-categories', 'browse-sites-all', 'signout-button', 'app-version', 'website-version']
    .map(id => settings[1].indexOf(`id="${id}"`));
  assert.ok(order.every(index => index >= 0), 'settings contains every control');
  assert.deepEqual(order, [...order].sort((a, b) => a - b), 'settings controls are in order');
  assert.match(settings[1], /<label\b[^>]*>[\s\S]*<input\b(?=[^>]*id="hide-offline-apps")(?=[^>]*type="checkbox")(?=[^>]*role="switch")/);
  assert.match(settings[1], /Hide offline apps/);
  assert.match(settings[1], /<fieldset\b[^>]*>\s*<legend>Browse sites<\/legend>/);
  for (const [id, label] of [['automatic', 'Automatic'], ['categories', 'Categories'], ['all', 'All sites']]) {
    assert.match(settings[1], new RegExp(`<label><input\\b(?=[^>]*id="browse-sites-${id}")(?=[^>]*type="radio")(?=[^>]*name="browse-sites")[^>]*/> ${label}</label>`));
  }
  assert.doesNotMatch(html, /<footer\b/);
  assert.equal((html.match(/id="manifest-name"/g) ?? []).length, 1);
  // @spec CLIENT-144
  const controls = header[1].match(/id="catalog-header-controls"[^>]*>([\s\S]*?<\/button>)\s*<\/div>/);
  assert.ok(controls, 'header controls are present');
  const back = controls[1].indexOf('id="header-back"');
  const tabs = controls[1].indexOf('id="catalog-tabs"');
  assert.ok(back >= 0 && back < tabs, 'Back leads the header controls row');
  assert.ok(tabs < controls[1].indexOf('id="settings-button"'), 'tab switcher precedes Settings in the header controls');
  assert.doesNotMatch(html.slice(html.indexOf('</header>')), /back-button/, 'content does not repeat a Back action');
});

// @spec CLIENT-115 CLIENT-122
it('keeps personal-site management in Settings and personal entries in the catalog', async () => {
  const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
  const catalog = html.match(/<section id="sites-panel"[^>]*>([\s\S]*?)<\/section>/);
  const settings = html.match(/<section id="settings-panel"[^>]*>([\s\S]*?)<\/section>\s*<\/main>/);
  assert.ok(catalog, 'catalog is present');
  assert.ok(settings, 'settings is present');
  for (const id of ['personal-sites', 'personal-add', 'personal-site-list', 'personal-editor', 'personal-delete']) {
    assert.match(settings[1], new RegExp(`id="${id}"`), `${id} is in Settings`);
    assert.doesNotMatch(catalog[1], new RegExp(`id="${id}"`), `${id} is not in the catalog`);
  }
});

// @spec CLIENT-049 CLIENT-086
it('opens Settings from the gear and returns to the same catalog view with in-app or platform Back', async () => {
  const page = await catalogPage({ name: 'Family Fortress', sites: [site('one', ['Media'])] });
  const { elements } = page;
  assert.equal(elements['settings-panel'].hidden, true);
  const groups = elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();

  for (const leave of [() => elements['header-back'].click(), () => page.platformBack()]) {
    await elements['settings-button'].click();
    assert.equal(elements['settings-panel'].hidden, false);
    assert.equal(elements['sites-panel'].hidden, true);
    assert.equal(elements['settings-origin'].textContent, 'https://digital-fortress.example');
    assert.equal(page.activeElement, elements['header-back']);
    await leave();
    await settle();
    assert.equal(elements['settings-panel'].hidden, true);
    assert.equal(elements['sites-panel'].hidden, false);
    assert.equal(elements['site-details'].hidden, false, 'site details are still open');
    assert.equal(page.activeElement, elements['settings-button']);
  }
  assert.equal(await page.platformBack(), true);
  assert.equal(elements['site-details'].hidden, true, 'platform Back continues to the category list');
  assert.equal(await page.platformBack(), true);
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-049 CLIENT-086 CLIENT-122
it('retains the open details after cancelling each personal-site action in Settings', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Personal', url: 'https://personal.test', categories: ['Media'] } };
  const loaded = () => profileView(false, { sites });
  const page = await catalogPage({ name: 'Fortress', sites: [site('one', ['Media'])] }, {
    commands: { profile_startup: loaded, refresh_profile: loaded },
  });
  const { elements } = page;
  elements['site-groups'].querySelectorAll('.category-card')[0].click();
  elements['site-groups'].querySelectorAll('.site-details-action')[0].click();
  for (const action of ['add', 'edit', 'delete']) {
    for (const platform of [false, true]) {
      await elements['settings-button'].click();
      const button = action === 'add' ? elements['personal-add']
        : elements['personal-site-list'].querySelectorAll(`.personal-${action}-action`)[0];
      await button.click();
      await elements['personal-cancel'].click();
      if (platform) await page.platformBack();
      else { await elements['header-back'].click(); await settle(); }
      assert.equal(elements['site-details'].hidden, false, `${action} preserves details`);
      assert.match(elements['site-details'].textContent, /one/);
    }
  }
});

// @spec CLIENT-086 CLIENT-121 CLIENT-122
it('retains the focused personal-site action across live profile and catalog updates', async () => {
  const id = '123e4567-e89b-42d3-a456-426614174000';
  const sites = { [id]: { name: 'Personal', url: 'https://personal.test' } };
  const loaded = () => profileView(false, { sites });
  const manifest = { name: 'Fortress', sites: [] };
  const page = await catalogPage(manifest, { commands: { profile_startup: loaded, refresh_profile: loaded } });
  const { elements } = page;
  await elements['settings-button'].click();
  for (const [action, event, payload] of [
    ['edit', 'profile-view', profileView(false, { revision: 1000, sites })],
    ['delete', 'session-view', { revision: 1001, status: 'upToDate', manifest }],
  ] as const) {
    const selector = `.personal-${action}-action`;
    elements['personal-site-list'].querySelectorAll(selector)[0].focus();
    await page.emit(event, payload);
    assert.equal(page.activeElement, elements['personal-site-list'].querySelectorAll(selector)[0]);
  }
});

// @spec CLIENT-143
it('preserves catalog focus across live updates and moves it when the focused site disappears', async () => {
  const manifest = { name: 'Fortress', sites: [site('photos'), site('films')] };
  const page = await catalogPage(manifest, { browse: 'all' });
  const groups = page.elements['site-groups'];
  const focused = groups.querySelectorAll('.site-card')[0];
  focused.focus();

  await page.emit('session-view', { revision: 100, status: 'upToDate', manifest });
  const refreshed = groups.querySelectorAll('.site-card');
  assert.equal(page.activeElement, refreshed[0]);

  await page.emit('session-view', {
    revision: 101, status: 'upToDate', manifest: { ...manifest, sites: [site('films')] },
  });
  const remaining = groups.querySelectorAll('.site-card');
  assert.equal(remaining.length, 1);
  assert.equal(page.activeElement, remaining[0]);
  assert.equal(page.activeElement.dataset.siteId, 'managed:films');

  const categoryManifest = {
    name: 'Fortress',
    sites: [site('photos', ['Media']), site('films', ['Media'])],
  };
  const categoryPage = await catalogPage(categoryManifest, { browse: 'categories' });
  const categoryGroups = categoryPage.elements['site-groups'];
  await categoryGroups.querySelectorAll('.category-card')[0].click();
  const categorySite = categoryGroups.querySelectorAll('.site-card')[0];
  categorySite.focus();
  await categoryPage.emit('session-view', {
    revision: 100,
    status: 'upToDate',
    manifest: { ...categoryManifest, sites: [site('films', ['Media'])] },
  });
  assert.equal(categoryPage.activeElement, categoryPage.elements['header-back']);
});

// @spec CLIENT-040 CLIENT-086
it('updates Settings while open and shows sign-in after signing out from it', async () => {
  const page = await catalogPage({ name: 'Family Fortress', sites: [] });
  const { elements } = page;
  await elements['settings-button'].click();
  await page.emit('session-connection', 'reconnecting');
  assert.match(elements['refresh-status'].textContent, /Reconnecting/);
  assert.equal(elements['settings-panel'].hidden, false);

  await elements['signout-button'].click();
  assert.equal(elements['settings-panel'].hidden, true);
  assert.equal(elements['signin-panel'].hidden, false);
  assert.equal(elements['catalog-header-controls'].hidden, true);
});

// @spec CLIENT-040 CLIENT-085
it('updates the shared header from the manifest and resets it after sign-out', async () => {
  const page = await catalogPage({ name: 'Family Fortress', description: 'Our sites', sites: [] }, {
    commands: { sign_out: () => ({ revision: 101, status: 'signedOut', manifest: null }) },
  });
  assert.equal(page.elements['manifest-name'].textContent, 'Family Fortress');
  assert.equal(page.elements['manifest-description'].textContent, 'Our sites');
  assert.equal(page.elements['manifest-description'].hidden, false);
  assert.equal(page.elements['catalog-header-controls'].hidden, false);

  await page.emit('session-view', { revision: 100, status: 'upToDate', manifest: { name: 'Updated Fortress', sites: [] } });
  assert.equal(page.elements['manifest-name'].textContent, 'Updated Fortress');
  assert.equal(page.elements['manifest-description'].hidden, true);

  await page.elements['signout-button'].click();
  assert.equal(page.elements['manifest-name'].textContent, 'Digital Fortress');
  assert.equal(page.elements['manifest-description'].hidden, true);
  assert.equal(page.elements['catalog-header-controls'].hidden, true);
});

// @spec CLIENT-085
it('uses a fallback title for a catalog without a manifest', async () => {
  const page = await catalogPage(null);
  assert.equal(page.elements['manifest-name'].textContent, 'Your Digital Fortress');
  assert.equal(page.elements['catalog-header-controls'].hidden, false);
});

// @spec CLIENT-040
it('offers sign-in in the header when a cached catalog requires authentication', async () => {
  const manifest = { name: 'Cached Fortress', sites: [] };
  const needsSignIn = () => ({ status: 'signInRequired', manifest });
  const page = await catalogPage(manifest, {
    commands: { session_startup: needsSignIn, refresh_manifest: needsSignIn },
  });
  assert.equal(page.elements['manifest-name'].textContent, 'Cached Fortress');
  assert.equal(page.elements['catalog-header-controls'].hidden, false);
  assert.equal(page.elements['header-signin'].hidden, false);
  assert.equal(page.elements['settings-button'].hidden, false);
});

// @spec CLIENT-076 CLIENT-077
it('shows muted offline apps by default, keeps guides, and blocks launches', async () => {
  const page = await catalogPage({ sites: [site('offline', ['Tools'], {
    isAvailable: false, url: 'https://offline.example', usageInstructions: 'Offline guide',
    apps: [{ name: 'Player', store: 'google', scheme: 'player://open', storeId: 'https://store.example/player' }],
  })] });
  assert.equal(page.elements['hide-offline-apps'].checked, false);
  const groups = page.elements['site-groups'];
  assert.match(groups.textContent, /1 site/);
  groups.querySelectorAll('.category-card')[0].click();
  const card = groups.querySelectorAll('.site-card')[0];
  assert.equal(card.dataset.available, 'false');
  assert.match(card.textContent, /Offline/);
  groups.querySelectorAll('.site-details-action')[0].click();
  const details = page.elements['site-details'];
  assert.equal(details.hidden, false);
  assert.match(details.textContent, /Offline/);
  assert.match(details.querySelectorAll('.instructions')[0].innerHTML, /Offline guide/);
  for (const selector of ['.details-open', '.details-open-in-app']) {
    const button = details.querySelectorAll(selector)[0];
    assert.ok(Object.hasOwn(button.attributes, 'disabled'));
    await button.click();
  }
  const openApp = details.querySelectorAll('.chip-button').find((button: any) => button.textContent === 'Open');
  assert.ok(Object.hasOwn(openApp.attributes, 'disabled'));
  await openApp.click();
  assert.equal(page.calls.some(call => call.command === 'open_external' || call.command === 'open_site_in_app'), false);
});

// @spec CLIENT-075 CLIENT-077 CLIENT-107
it('saves the account preference, updates categories, and restores an all-offline catalog', async () => {
  const manifest = { sites: [
    site('offline', ['Offline category'], { isAvailable: false }),
    site('old-server', ['Online category']),
  ] };
  const accountProfile = { value: false, isSet: false };
  const page = await catalogPage(manifest, { accountProfile });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  await page.elements['hide-offline-apps'].change(true);
  assert.equal(page.calls.filter(call => call.command === 'save_hide_offline_apps').length, 1);
  assert.equal(page.storage.has('hideOfflineApps'), false);
  assert.equal(page.elements['site-details'].hidden, true);
  assert.doesNotMatch(groups.textContent, /Offline category/);
  assert.match(groups.textContent, /Online category/);
  const restored = await catalogPage(manifest, { accountProfile });
  assert.equal(restored.elements['hide-offline-apps'].checked, true);
  assert.doesNotMatch(restored.elements['site-groups'].textContent, /Offline category/);

  page.setManifest({ sites: [manifest.sites[0]] });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['hide-offline-apps'].hidden, false);
  assert.equal(groups.querySelectorAll('.category-card').length, 0);
  await page.elements['hide-offline-apps'].change(false);
  assert.match(groups.textContent, /Offline category/);
});

// @spec CLIENT-111 CLIENT-109
it('reports a legacy migration storage failure without claiming it was imported', async () => {
  const page = await catalogPage({ sites: [site('offline', ['Tools'], { isAvailable: false })] }, {
    storageError: new Error('Storage unavailable'),
  });
  assert.match(page.elements['offline-filter-status'].textContent, /Storage unavailable/);
  assert.equal(page.calls.some(call => call.command === 'migrate_hide_offline_apps'), false);
});

// @spec CLIENT-077 CLIENT-111
it('lets explicit server false win over an unowned legacy true value', async () => {
  const storage = new Map([['hideOfflineApps', 'true']]);
  const page = await catalogPage({ sites: [site('offline', ['Tools'], { isAvailable: false })] }, {
    storage, accountProfile: { value: false, isSet: true },
  });
  assert.equal(page.elements['hide-offline-apps'].checked, false);
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
  const migration = page.calls.find(call => call.command === 'migrate_hide_offline_apps');
  assert.equal(migration.args.scope, 'account-instance-scope');
  assert.equal(migration.args.value, true);
  assert.equal(storage.has('hideOfflineApps'), false);
});

// @spec CLIENT-111
it('imports legacy false instead of treating it as a missing preference', async () => {
  const storage = new Map([['hideOfflineApps', 'false']]);
  const accountProfile = { value: false, isSet: false };
  const page = await catalogPage({ sites: [] }, { storage, accountProfile });
  const migration = page.calls.find(call => call.command === 'migrate_hide_offline_apps');
  assert.equal(migration.args.value, false);
  assert.equal(accountProfile.isSet, true);
  assert.equal(page.elements['hide-offline-apps'].checked, false);
  assert.equal(storage.has('hideOfflineApps'), false);
});

// @spec CLIENT-110 CLIENT-107 CLIENT-109
it('keeps a failed draft, shows the last saved value, and retries explicitly after a conflict', async () => {
  let attempts = 0;
  const page = await catalogPage({ sites: [site('offline', ['Tools'], { isAvailable: false })] }, {
    commands: {
      save_hide_offline_apps: ({ value }) => ++attempts === 1
        ? profileView(false, { outcome: 'conflict', error: 'The profile changed in another session.' })
        : profileView(value, { outcome: 'saved' }),
    },
  });
  await page.elements['hide-offline-apps'].change(true);
  assert.equal(page.elements['hide-offline-apps'].checked, true);
  assert.match(page.elements['offline-filter-status'].textContent, /unsaved/i);
  assert.match(page.elements['offline-filter-status'].textContent, /last saved.*off/i);
  assert.equal(page.elements['offline-filter-retry'].hidden, false);
  assert.equal(attempts, 1);
  await page.elements['offline-filter-retry'].click();
  assert.equal(attempts, 2);
  assert.equal(page.elements['offline-filter-status'].hidden, true);
});

// @spec CLIENT-107 CLIENT-109
it('offers profile reauthentication without losing or automatically saving the draft', async () => {
  const manifest = { name: 'Current Fortress', sites: [] };
  let attempts = 0;
  let completeSignIn!: Settle;
  const page = await catalogPage(manifest, {
    commands: {
      save_hide_offline_apps: ({ value }) => ++attempts === 1
        ? profileView(false, { status: 'signInRequired', canWrite: false, outcome: 'failed' })
        : profileView(value, { outcome: 'saved' }),
      sign_in: () => new Promise(resolve => { completeSignIn = resolve; }),
    },
  });
  await page.elements['hide-offline-apps'].change(true);
  assert.equal(page.elements['header-signin'].hidden, false);
  assert.equal(page.elements['hide-offline-apps'].disabled, true);
  assert.match(page.elements['offline-filter-status'].textContent, /Sign in again/);

  const signIn = page.elements['header-signin'].click();
  await settle();
  assert.equal(page.elements['header-signin'].disabled, true);
  completeSignIn({ status: 'upToDate', manifest });
  await signIn;
  assert.equal(page.elements['header-signin'].hidden, true);
  assert.equal(page.elements['hide-offline-apps'].checked, true);
  assert.equal(page.elements['offline-filter-retry'].hidden, false);
  assert.equal(attempts, 1);
  await page.elements['offline-filter-retry'].click();
  assert.equal(attempts, 2);
  assert.equal(page.elements['offline-filter-status'].hidden, true);
});

// @spec CLIENT-100 CLIENT-110 CLIENT-109
it('shows a cached preference as stale and forbids offline edits', async () => {
  const page = await catalogPage({ sites: [site('offline', ['Tools'], { isAvailable: false })] }, {
    commands: {
      profile_startup: () => profileView(true, { status: 'stale', canWrite: false }),
      refresh_profile: () => profileView(true, { status: 'stale', canWrite: false, error: 'Connection unavailable.' }),
    },
  });
  assert.equal(page.elements['hide-offline-apps'].checked, true);
  assert.equal(page.elements['hide-offline-apps'].disabled, true);
  assert.match(page.elements['offline-filter-status'].textContent, /stale|out of date/i);
  await page.elements['hide-offline-apps'].change(false);
  assert.equal(page.calls.some(call => call.command === 'save_hide_offline_apps'), false);
});

// @spec CLIENT-111 CLIENT-108 CLIENT-109
it('replays the same scoped legacy migration after an uncertain failure', async () => {
  const storage = new Map([['hideOfflineApps', 'true']]);
  let attempts = 0;
  const page = await catalogPage({ sites: [] }, {
    storage,
    commands: {
      migrate_hide_offline_apps: ({ value }) => ++attempts === 1
        ? profileView(false, { status: 'stale', canWrite: false, outcome: 'failed', error: 'Connection unavailable.' })
        : profileView(value, { outcome: 'imported' }),
    },
  });
  assert.equal(storage.get('hideOfflineApps'), 'true');
  assert.match(page.elements['offline-filter-status'].textContent, /migration/i);
  await page.elements['refresh-button'].click();
  const migrations = page.calls.filter(call => call.command === 'migrate_hide_offline_apps');
  assert.equal(migrations.length, 2);
  assert.equal(migrations[0].args.id, migrations[1].args.id);
  assert.equal(migrations[0].args.scope, migrations[1].args.scope);
  assert.equal(storage.has('hideOfflineApps'), false);
  assert.equal(page.elements['hide-offline-apps'].checked, true);
});

// @spec CLIENT-111 CLIENT-108 CLIENT-109
it('retains a legacy value if a completed migration belongs to another scope or value', async () => {
  for (const [scope, value] of [['previous-account', true], ['account-instance-scope', false]]) {
    const storage = new Map([
      ['hideOfflineApps', 'true'],
      ['hideOfflineApps.accountMigration.v1', JSON.stringify({
        scope, value, id: '123e4567-e89b-42d3-a456-426614174000', status: 'complete',
      })],
    ]);
    const page = await catalogPage({ sites: [] }, { storage });
    assert.equal(storage.get('hideOfflineApps'), 'true');
    assert.equal(page.calls.some(call => call.command === 'migrate_hide_offline_apps'), false);
    assert.match(page.elements['offline-filter-status'].textContent, /retained/i);
  }
});

// @spec CLIENT-111 CLIENT-108 CLIENT-109
it('does not remove a changed legacy value after a migration response', async () => {
  const storage = new Map([['hideOfflineApps', 'true']]);
  let resolveMigration!: Settle;
  const page = await catalogPage({ sites: [] }, {
    storage,
    waitForStartup: false,
    commands: {
      migrate_hide_offline_apps: () => new Promise(resolve => { resolveMigration = resolve; }),
    },
  });
  for (let attempt = 0; attempt < 10 && !resolveMigration; attempt++) await settle();
  assert.ok(resolveMigration, 'migration was started');
  storage.set('hideOfflineApps', 'false');
  resolveMigration(profileView(true, { outcome: 'imported' }));
  await page.startup;
  assert.equal(storage.get('hideOfflineApps'), 'false');
  assert.match(page.elements['offline-filter-status'].textContent, /retained/i);
  await page.elements['refresh-button'].click();
  assert.equal(storage.get('hideOfflineApps'), 'false');
  assert.match(page.elements['offline-filter-status'].textContent, /retained/i);
});

// @spec CLIENT-111 CLIENT-119
it('still migrates a legacy value when a pushed profile view supersedes the refresh response', async () => {
  const storage = new Map([['hideOfflineApps', 'true']]);
  let resolveRefresh!: Settle;
  const page = await catalogPage({ sites: [] }, {
    storage,
    waitForStartup: false,
    commands: {
      refresh_profile: () => new Promise(resolve => { resolveRefresh = resolve; }),
      migrate_hide_offline_apps: ({ value }) => profileView(value, { revision: 2000, outcome: 'imported' }),
    },
  });
  for (let attempt = 0; attempt < 10 && !resolveRefresh; attempt++) await settle();
  assert.ok(resolveRefresh, 'refresh was started');
  await page.emit('profile-view', profileView(false, { revision: 1000, isSet: false }));
  resolveRefresh(profileView(false, { isSet: false }));
  await page.startup;
  const migration = page.calls.find(call => call.command === 'migrate_hide_offline_apps');
  assert.equal(migration?.args.value, true);
  assert.equal(storage.has('hideOfflineApps'), false);
  assert.equal(page.elements['hide-offline-apps'].checked, true);
});

// @spec CLIENT-111 CLIENT-121
it('completes a confirmed legacy migration when a pushed profile view supersedes its response', async () => {
  const storage = new Map([['hideOfflineApps', 'true']]);
  let resolveMigration!: Settle;
  const page = await catalogPage({ sites: [] }, {
    storage,
    waitForStartup: false,
    commands: {
      refresh_profile: () => profileView(false, { isSet: false }),
      migrate_hide_offline_apps: () => new Promise(resolve => { resolveMigration = resolve; }),
    },
  });
  for (let attempt = 0; attempt < 10 && !resolveMigration; attempt++) await settle();
  assert.ok(resolveMigration, 'migration was started');
  await page.emit('profile-view', profileView(true, { revision: 1000 }));
  resolveMigration(profileView(true, { outcome: 'imported' }));
  await page.startup;
  assert.equal(storage.has('hideOfflineApps'), false);
  assert.equal(JSON.parse(storage.get('hideOfflineApps.accountMigration.v1')!).status, 'complete');
  assert.doesNotMatch(page.elements['offline-filter-status'].textContent, /migration/i);
});

// @spec CLIENT-111 CLIENT-108 CLIENT-109
it('keeps an abandoned migration visible and never sends it to a new scope', async () => {
  const storage = new Map([
    ['hideOfflineApps', 'true'],
    ['hideOfflineApps.accountMigration.v1', JSON.stringify({
      scope: 'previous-account', value: true,
      id: '123e4567-e89b-42d3-a456-426614174000', status: 'pending',
    })],
  ]);
  const page = await catalogPage({ sites: [] }, { storage });
  assert.equal(JSON.parse(storage.get('hideOfflineApps.accountMigration.v1')!).status, 'abandoned');
  assert.match(page.elements['offline-filter-status'].textContent, /retained/i);
  await page.elements['refresh-button'].click();
  assert.equal(storage.get('hideOfflineApps'), 'true');
  assert.equal(page.calls.some(call => call.command === 'migrate_hide_offline_apps'), false);
  assert.match(page.elements['offline-filter-status'].textContent, /retained/i);
});

// @spec CLIENT-107 CLIENT-108 CLIENT-109
it('explains why an unsaved draft is discarded when the profile scope changes', async () => {
  const page = await catalogPage({ sites: [] }, {
    commands: {
      save_hide_offline_apps: () => profileView(false, { outcome: 'conflict' }),
    },
  });
  await page.elements['hide-offline-apps'].change(true);
  assert.match(page.elements['offline-filter-status'].textContent, /unsaved/i);
  page.setCommand('refresh_profile', () => profileView(false, { scope: 'another-account' }));
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['hide-offline-apps'].checked, false);
  assert.match(page.elements['offline-filter-status'].textContent, /previous unsaved preference/i);
});

// @spec CLIENT-107 CLIENT-108
it('ignores a delayed save response after sign-out', async () => {
  let resolveSave!: Settle;
  const page = await catalogPage({ sites: [] }, {
    commands: {
      save_hide_offline_apps: () => new Promise(resolve => { resolveSave = resolve; }),
    },
  });
  const save = page.elements['hide-offline-apps'].change(true);
  await page.elements['signout-button'].click();
  resolveSave(profileView(true, { outcome: 'saved' }));
  await save;
  assert.equal(page.elements['hide-offline-apps'].checked, false);
  assert.equal(page.elements['hide-offline-apps'].disabled, true);
  assert.equal(page.elements['offline-filter-status'].hidden, true);
});

// @spec CLIENT-107 CLIENT-109
it('refreshes the profile after a manual refresh requested during a pending save', async () => {
  let resolveSave!: Settle;
  let reads = 0;
  const page = await catalogPage({ sites: [] }, {
    commands: {
      refresh_profile: () => { reads++; return profileView(false); },
      save_hide_offline_apps: () => new Promise(resolve => { resolveSave = resolve; }),
    },
  });
  const save = page.elements['hide-offline-apps'].change(true);
  await page.elements['refresh-button'].click();
  assert.equal(reads, 1);
  resolveSave(profileView(false, { outcome: 'conflict' }));
  await save;
  for (let attempt = 0; attempt < 10 && reads < 2; attempt++) await settle();
  assert.equal(reads, 2);
  assert.match(page.elements['offline-filter-status'].textContent, /unsaved/i);
  assert.equal(page.calls.filter(call => call.command === 'save_hide_offline_apps').length, 1);
});

// @spec CLIENT-067 CLIENT-068
it('shows only bootstrap until the saved origin and session resolve, then displays cached sites without a network wait', async () => {
  let resolveOrigin!: Settle;
  let resolveSession!: Settle;
  let resolveNetwork!: Settle;
  let resolveRefresh!: Settle;
  const origin = new Promise(resolve => { resolveOrigin = resolve; });
  const session = new Promise(resolve => { resolveSession = resolve; });
  const network = new Promise(resolve => { resolveNetwork = resolve; });
  const refresh = new Promise(resolve => { resolveRefresh = resolve; });
  const manifest = { name: 'Cached Fortress', sites: [site('media', ['Entertainment'])] };
  const page = await catalogPage(manifest, {
    startDigitalFortress: false,
    homeNetwork: () => network,
    commands: {
      saved_digital_fortress_url: () => origin,
      session_startup: () => session,
      refresh_manifest: () => refresh,
    },
  });
  const assertBootstrapping = () => {
    assert.equal(page.elements['bootstrap-view'].hidden, false);
    assert.equal(page.elements['onboarding-view'].hidden, true);
    assert.equal(page.elements['digital-fortress-view'].hidden, true);
  };
  assertBootstrapping();
  resolveOrigin('https://digital-fortress.example');
  await settle();
  assertBootstrapping();
  resolveSession({ status: 'refreshing', manifest });
  await settle();
  assert.equal(page.elements['bootstrap-view'].hidden, true);
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  assert.equal(page.elements['signin-panel'].hidden, true);
  assert.equal(page.elements['sites-panel'].hidden, false);
  assert.equal(page.elements['manifest-name'].textContent, 'Cached Fortress');
  assert.equal(page.calls.some(call => call.command === 'refresh_manifest'), false);
  resolveNetwork(true);
  await settle();
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  assert.equal(page.elements['signin-panel'].hidden, true);
  assert.equal(page.calls.some(call => call.command === 'refresh_manifest'), true);
  resolveRefresh({ status: 'upToDate', manifest });
  await settle();
});

// @spec CLIENT-068
it('dismisses bootstrap for a missing origin, a signed-out session, or a non-native preview', async () => {
  for (const options of [
    {},
    { commands: { saved_digital_fortress_url: () => 'https://digital-fortress.example', session_startup: () => ({ status: 'signedOut', manifest: null }) } },
    { nativeHost: false },
  ]) {
    const page = await catalogPage(null, { ...options, startDigitalFortress: false });
    await settle();
    assert.equal(page.elements['bootstrap-view'].hidden, true);
    const signedOut = Boolean(options.commands);
    assert.equal(page.elements['onboarding-view'].hidden, signedOut);
    assert.equal(page.elements['digital-fortress-view'].hidden, !signedOut);
    if (signedOut) {
      assert.equal(page.elements['signin-panel'].hidden, false);
      assert.equal(page.elements['sites-panel'].hidden, true);
      assert.equal(page.calls.some(call => call.command === 'refresh_manifest'), false);
    }
  }
});

// @spec CLIENT-015 CLIENT-036 CLIENT-071
it('automatically starts browser sign-in only for an explicit Connect handoff and preserves cancellation and retry', async () => {
  let rejectSignIn!: Settle;
  const page = await catalogPage(null, {
    startDigitalFortress: false,
    commands: {
      session_startup: () => ({ status: 'signedOut', manifest: null }),
      sign_in: () => new Promise((resolve, reject) => { rejectSignIn = reject; }),
      cancel_sign_in: () => { rejectSignIn(new Error('Sign-in cancelled')); },
    },
  });
  await page.showDigitalFortress('https://saved.example.com');
  assert.equal(page.calls.some(call => call.command === 'sign_in'), false);

  const pending = page.showDigitalFortress('https://resolved.example.com', { autoSignIn: true });
  await settle();
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  assert.equal(page.elements['signin-origin'].textContent, 'https://resolved.example.com');
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  assert.equal(page.elements['change-address'].disabled, true);
  assert.equal(page.elements['digital-fortress-banner-cancel'].hidden, false);
  await page.elements['signin-button'].click();
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  await page.elements['digital-fortress-banner-cancel'].click();
  await pending;
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /Sign-in cancelled/);
  assert.equal(page.elements['signin-button'].disabled, false);
  assert.equal(page.elements['change-address'].disabled, false);
  const retry = page.elements['signin-button'].click();
  await settle();
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 2);
  await page.elements['digital-fortress-banner-cancel'].click();
  await retry;
});

// @spec CLIENT-071
it('refreshes and displays the catalog after automatically signing in', async () => {
  const manifest = { name: 'Connected Fortress', sites: [site('media', ['Entertainment'])] };
  const page = await catalogPage(manifest, {
    startDigitalFortress: false,
    commands: {
      session_startup: () => ({ status: 'signedOut', manifest: null }),
      sign_in: () => ({ status: 'refreshing', manifest: null }),
    },
  });

  await page.showDigitalFortress('https://resolved.example.com', { autoSignIn: true });
  await settle();
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  assert.equal(page.elements['signin-panel'].hidden, true);
  assert.equal(page.elements['sites-panel'].hidden, false);
  assert.equal(page.elements['manifest-name'].textContent, 'Connected Fortress');
});

// @spec CLIENT-071 CLIENT-077
it('applies the saved offline filter after connecting and signing in', async () => {
  const manifest = { sites: [
    site('online', ['Online']),
    site('offline', ['Offline'], { isAvailable: false }),
  ] };
  const page = await catalogPage(manifest, {
    startDigitalFortress: false,
    withOnboarding: true,
    storage: new Map([['hideOfflineApps', 'true']]),
    commands: {
      check_digital_fortress_url: () => ({ origin: 'https://resolved.example.com', outcome: { kind: 'signInRequired' } }),
      save_digital_fortress_url: args => args.origin,
      session_startup: () => ({ status: 'signedOut', manifest: null }),
      sign_in: () => ({ status: 'refreshing', manifest: null }),
    },
  });
  page.elements['digital-fortress-url'].value = 'fortress.example';
  await page.elements['digital-fortress-url-form'].listeners.submit({ preventDefault() {} });
  await settle();
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  assert.equal(page.elements['sites-panel'].hidden, false);
  assert.equal(page.elements['hide-offline-apps'].checked, true);
  assert.match(page.elements['site-groups'].textContent, /Online/);
  assert.doesNotMatch(page.elements['site-groups'].textContent, /Offline/);
  await page.elements['hide-offline-apps'].change(false);
  assert.match(page.elements['site-groups'].textContent, /Offline/);
});

// @spec CLIENT-071 CLIENT-072 CLIENT-085
it('connects through both frontend modules and leaves the address usable while the post-login catalog refresh is pending', async () => {
  let resolveRefresh!: Settle;
  const refresh = new Promise(resolve => { resolveRefresh = resolve; });
  const page = await catalogPage(null, {
    startDigitalFortress: false,
    withOnboarding: true,
    commands: {
      check_digital_fortress_url: () => ({ origin: 'https://resolved.example.com', outcome: { kind: 'signInRequired' } }),
      save_digital_fortress_url: args => args.origin,
      session_startup: () => ({ status: 'signedOut', manifest: null }),
      sign_in: () => ({ status: 'refreshing', manifest: null }),
      refresh_manifest: () => refresh,
    },
  });
  page.elements['digital-fortress-url'].value = 'alias.example.com';
  const connecting = page.elements['digital-fortress-url-form'].listeners.submit({ preventDefault() {} });
  await settle();
  const connectCommands = page.calls.map(call => call.command).filter(command =>
    ['check_digital_fortress_url', 'save_digital_fortress_url', 'sign_in', 'refresh_manifest'].includes(command));
  assert.deepEqual(connectCommands, ['check_digital_fortress_url', 'save_digital_fortress_url', 'sign_in', 'refresh_manifest']);
  await page.elements['change-address'].click();
  assert.equal(page.elements['onboarding-view'].hidden, false);
  assert.equal(page.elements['digital-fortress-url'].disabled, false);
  assert.equal(page.elements['digital-fortress-connect'].disabled, false);
  resolveRefresh({ status: 'upToDate', manifest: { name: 'Old Fortress', sites: [] } });
  await connecting;
  await settle();
  assert.equal(page.elements['manifest-name'].textContent, 'Digital Fortress');
  assert.equal(page.elements['catalog-header-controls'].hidden, true);
});

// @spec CLIENT-028 CLIENT-049 CLIENT-071
it('invalidates a pending check when platform Back leaves Change address', async () => {
  let resolveCheck!: Settle;
  const check = new Promise(resolve => { resolveCheck = resolve; });
  let resolveSignIn!: Settle;
  const signIn = new Promise(resolve => { resolveSignIn = resolve; });
  const page = await catalogPage(null, {
    startDigitalFortress: false,
    withOnboarding: true,
    commands: {
      session_startup: () => ({ status: 'signedOut', manifest: null }),
      check_digital_fortress_url: () => check,
      sign_in: () => signIn,
    },
  });
  await page.showDigitalFortress('https://old.example.com');
  page.elements['change-address'].click();
  page.elements['digital-fortress-url'].value = 'new.example.com';
  const connecting = page.elements['digital-fortress-url-form'].listeners.submit({ preventDefault() {} });
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, true);
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  const signingIn = page.elements['signin-button'].click();
  resolveCheck({ origin: 'https://new.example.com', outcome: { kind: 'reachable' } });
  await connecting;
  assert.equal(page.calls.some(call => call.command === 'save_digital_fortress_url'), false);
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  assert.equal(page.elements['signin-origin'].textContent, 'https://old.example.com');
  resolveSignIn({ status: 'signedOut', manifest: null });
  await signingIn;
  page.elements['change-address'].click();
  assert.equal(page.elements['digital-fortress-connect'].disabled, false);
  assert.equal(page.elements['digital-fortress-status'].textContent, '');
});

// @spec CLIENT-049 CLIENT-071 CLIENT-072
it('keeps platform Back in Change address while saving and handing off to sign-in', async () => {
  let resolveSave!: Settle;
  let resolveStartup!: Settle;
  let resolveSignIn!: Settle;
  const save = new Promise(resolve => { resolveSave = resolve; });
  const startup = new Promise(resolve => { resolveStartup = resolve; });
  const signIn = new Promise(resolve => { resolveSignIn = resolve; });
  let starts = 0;
  const page = await catalogPage(null, {
    startDigitalFortress: false,
    withOnboarding: true,
    commands: {
      check_digital_fortress_url: () => ({ origin: 'https://new.example.com', outcome: { kind: 'reachable' } }),
      save_digital_fortress_url: () => save,
      session_startup: () => ++starts === 1 ? { status: 'signedOut', manifest: null } : startup,
      sign_in: () => signIn,
    },
  });
  await page.showDigitalFortress('https://old.example.com');
  page.elements['change-address'].click();
  const connecting = page.elements['digital-fortress-url-form'].listeners.submit({ preventDefault() {} });
  await settle();
  assert.equal(page.elements['digital-fortress-url'].disabled, true);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, false);
  assert.equal(page.elements['digital-fortress-view'].hidden, true);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, false);
  resolveSave('https://new.example.com');
  await settle();
  assert.equal(page.elements['bootstrap-view'].hidden, false);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['bootstrap-view'].hidden, false);
  assert.equal(page.elements['digital-fortress-view'].hidden, true);
  resolveStartup({ status: 'signedOut', manifest: null });
  await connecting;
  assert.equal(page.calls.filter(call => call.command === 'sign_in').length, 1);
  assert.equal(page.elements['signin-origin'].textContent, 'https://new.example.com');
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  resolveSignIn({ status: 'signedOut', manifest: null });
  await settle();
});

// @spec CLIENT-049 CLIENT-071 CLIENT-072
it('allows platform Back after a save failure without starting sign-in', async () => {
  let rejectSave!: Settle;
  const save = new Promise((resolve, reject) => { rejectSave = reject; });
  const page = await catalogPage(null, {
    startDigitalFortress: false,
    withOnboarding: true,
    commands: {
      check_digital_fortress_url: () => ({ origin: 'https://new.example.com', outcome: { kind: 'reachable' } }),
      save_digital_fortress_url: () => save,
      session_startup: () => ({ status: 'signedOut', manifest: null }),
    },
  });
  await page.showDigitalFortress('https://old.example.com');
  page.elements['change-address'].click();
  const connecting = page.elements['digital-fortress-url-form'].listeners.submit({ preventDefault() {} });
  await settle();
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, false);
  rejectSave(new Error('Could not save address'));
  await connecting;
  assert.match(page.elements['digital-fortress-status'].textContent, /Could not save address/);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  assert.equal(page.calls.some(call => call.command === 'sign_in'), false);
});

// @spec CLIENT-069
it('dismisses bootstrap and shows saved-origin or session restoration failures', async () => {
  for (const failure of ['saved_digital_fortress_url', 'session_startup']) {
    const page = await catalogPage(null, {
      startDigitalFortress: false,
      commands: {
        saved_digital_fortress_url: () => 'https://digital-fortress.example',
        [failure]: () => { throw new Error(`${failure} failed`); },
      },
    });
    await settle();
    assert.equal(page.elements['bootstrap-view'].hidden, true);
    const status = page.elements[failure === 'saved_digital_fortress_url' ? 'digital-fortress-status' : 'digital-fortress-banner-text'];
    assert.match(status.textContent, new RegExp(`${failure} failed`));
    assert.equal(page.elements[failure === 'saved_digital_fortress_url' ? 'onboarding-view' : 'digital-fortress-view'].hidden, false);
  }
});

// @spec CLIENT-050
it('offers Open in app only for HTTPS sites and sends the site ID to the host', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('media', ['Entertainment'], { url: 'https://media.example.com/watch' }),
    site('legacy', ['Entertainment'], { url: 'http://legacy.example.com' }),
    site('malformed', ['Entertainment'], { url: 'https:media.example.com' }),
    site('credentialed', ['Entertainment'], { url: 'https://user@media.example.com' }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action').find((card: any) => card.dataset.siteId === 'managed:media').click();

  const details = page.elements['site-details'];
  const embeddedAction = details.querySelectorAll('.details-open-in-app')[0];
  assert.ok(embeddedAction);
  assert.ok(details.querySelectorAll('.details-open').length);
  await embeddedAction.click();
  const args = page.calls.find(call => call.command === 'open_site_in_app')?.args;
  assert.equal(args?.siteId, 'managed:media');
  assert.equal(Object.keys(args ?? {}).join(','), 'siteId');

  for (const siteId of ['legacy', 'malformed', 'credentialed']) {
    page.elements['header-back'].click();
    groups.querySelectorAll('.site-details-action').find((card: any) => card.dataset.siteId === `managed:${siteId}`).click();
    assert.equal(page.elements['site-details'].querySelectorAll('.details-open-in-app').length, 0);
  }
});

// @spec CLIENT-061 CLIENT-062
it('keeps internal sites hidden until the initial interface check succeeds', async () => {
  let resolveCheck!: Settle;
  let notifyCheckStarted!: Settle;
  const checkStarted = new Promise(resolve => { notifyCheckStarted = resolve; });
  let calls = 0;
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('public', ['shared']), site('internal', ['shared'], { isInternal: true }),
  ] }, {
    waitForStartup: false,
    homeNetwork: () => {
      if (calls++ > 0) return true;
      notifyCheckStarted();
      return new Promise(resolve => { resolveCheck = resolve; });
    },
  });
  await checkStarted;
  const groups = page.elements['site-groups'];
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /1 site/);

  resolveCheck(true);
  await page.startup;
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /2 sites/);
});

// @spec CLIENT-061 CLIENT-062
it('hides internal sites and category counts off network, then updates on network changes', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('public', ['shared']), site('private', ['shared']),
    site('internal', ['shared'], { isInternal: true }),
    site('internal-only', ['private-network'], { isInternal: true }),
  ] }, { homeNetwork: false });
  const groups = page.elements['site-groups'];
  assert.deepEqual(groups.querySelectorAll('.category-card').map((card: any) => card.dataset.category), ['shared']);
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /2 sites/);
  groups.querySelectorAll('.category-card')[0].click();
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:public', 'managed:private']);

  assert.equal([...page.timers.values()][0].delay, 10_000);
  page.setHomeNetwork(true);
  await page.tickNetwork();
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:public', 'managed:private', 'managed:internal']);
  groups.querySelectorAll('.site-details-action')[2].click();
  assert.equal(page.elements['site-details'].hidden, false);

  page.setHomeNetwork(false);
  await page.focus();
  assert.equal(page.elements['site-details'].hidden, true);
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:public', 'managed:private']);
  await page.elements['signout-button'].click();
  assert.equal(page.timers.size, 0);
});

// @spec CLIENT-061 CLIENT-062
it('reports interface inspection errors without showing internal sites and recovers', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('public', ['shared']), site('internal', ['shared'], { isInternal: true }),
  ] }, { homeNetwork: new Error('interface enumeration failed') });
  const groups = page.elements['site-groups'];
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /1 site/);
  assert.equal(page.elements['network-status'].hidden, false);
  assert.match(page.elements['network-status'].textContent, /network/i);

  page.setHomeNetwork(true);
  await page.tickNetwork();
  assert.equal(page.elements['network-status'].hidden, true);
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /2 sites/);

  page.setHomeNetwork(new Error('interface enumeration failed again'));
  await page.tickNetwork();
  assert.equal(page.elements['network-status'].hidden, false);
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /1 site/);
});

// @spec CLIENT-061 CLIENT-062
it('returns from a hidden internal-only category when the app returns to the foreground', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('public', ['shared']), site('internal', ['local'], { isInternal: true }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[1].click();
  groups.querySelectorAll('.site-details-action')[0].click();

  page.setHomeNetwork(false);
  await page.foreground();

  assert.equal(page.elements['site-details'].hidden, true);
  assert.deepEqual(groups.querySelectorAll('.category-card').map((card: any) => card.dataset.category), ['shared']);
  assert.equal(page.activeElement.dataset.category, 'shared');
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-049 CLIENT-061 CLIENT-062
it('restarts network checks after platform back from Change address', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('public', ['shared']), site('internal', ['shared'], { isInternal: true }),
  ] });
  const groups = page.elements['site-groups'];
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /2 sites/);
  page.elements['change-address'].click();
  assert.equal(page.timers.size, 0);

  page.setHomeNetwork(false);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.timers.size, 1);
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /1 site/);

  page.setHomeNetwork(true);
  await page.tickNetwork();
  assert.match(groups.querySelectorAll('.category-card')[0].textContent, /2 sites/);
});

// @spec CLIENT-061 CLIENT-062
it('preserves the focused details control when the network status is unchanged', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('internal', ['local'], { isInternal: true }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  const details = page.elements['site-details'];
  const back = page.elements['header-back'];
  assert.equal(page.activeElement, back);

  await page.tickNetwork();

  assert.equal(back.hidden, false);
  assert.equal(page.activeElement, back);
});

// @spec CLIENT-061 CLIENT-062
it('drops obsolete checks after a refreshed manifest changes the ranges', async () => {
  const page = await catalogPage({
    name: 'Digital Fortress', homeNetworkCidrs: ['10.0.0.0/8'],
    sites: [site('internal', ['local'], { isInternal: true })],
  }, { homeNetwork: false });
  let resolveOld!: Settle;
  page.setHomeNetwork(() => new Promise(resolve => { resolveOld = resolve; }));
  const oldCheck = page.tickNetwork();

  page.setManifest({
    name: 'Digital Fortress', homeNetworkCidrs: ['192.0.2.0/24'],
    sites: [site('internal', ['local'], { isInternal: true })],
  });
  page.setHomeNetwork(true);
  await page.elements['refresh-button'].click();
  assert.equal(page.networkRequests.at(-1).homeNetworkCidrs[0], '192.0.2.0/24');
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
  resolveOld(false);
  await oldCheck;
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
});

// @spec CLIENT-062
it('does not let an older interface check override a newer result', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('internal', ['local'], { isInternal: true }),
  ] }, { homeNetwork: false });
  const resolvers: Settle[] = [];
  page.setHomeNetwork(() => new Promise(resolve => resolvers.push(resolve)));
  const older = page.tickNetwork();
  const newer = page.focus();

  resolvers[1](true);
  await newer;
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
  resolvers[0](false);
  await older;
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
});

// @spec CLIENT-056
it('assigns category tones by display order and repeats after the palette ends', () => {
  assert.deepEqual([0, 1, 5, 6, 7].map(categoryTone), ['1', '2', '6', '1', '2']);
});

// @spec CLIENT-056
it('colors category tiles and their site cards and previews up to three site icons', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('a', ['media'], { icon: 'bi-film' }), site('b', ['media'], { icon: 'bi-music-note' }),
    site('c', ['media'], { icon: 'bi-camera' }), site('d', ['media'], { icon: 'bi-book' }), site('e', ['family']),
  ] });
  const groups = page.elements['site-groups'];
  const categories = groups.querySelectorAll('.category-card');
  assert.deepEqual(categories.map((card: any) => card.dataset.tone), ['1', '2']);
  const preview = categories[0].querySelectorAll('.category-preview')[0];
  assert.deepEqual(preview.children.map((child: any) => child.className), ['bi bi-film', 'bi bi-music-note', 'bi bi-camera']);
  categories[1].click();
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.tone), ['2']);
});

// @spec CLIENT-058
it('presents Open site as the primary action and Open in app as secondary', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [site('media', ['media'], { url: 'https://media.example.com' })] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  const details = page.elements['site-details'];
  assert.match(details.querySelectorAll('.details-open')[0].className, /\bprimary-button\b/);
  const inApp = details.querySelectorAll('.details-open-in-app')[0].className;
  assert.match(inApp, /\bsecondary-button\b/);
  assert.doesNotMatch(inApp, /\bprimary-button\b/);
});

// @spec CLIENT-056 CLIENT-061 CLIENT-062
it('keeps visible category colors and previews consistent as the network changes', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('internal', ['local'], { isInternal: true, icon: 'bi-lock' }),
    site('public', ['shared'], { icon: 'bi-star' }),
    site('internal-shared', ['shared'], { isInternal: true, icon: 'bi-key' }),
  ] }, { homeNetwork: false });
  const groups = page.elements['site-groups'];
  const categories = groups.querySelectorAll('.category-card');
  assert.deepEqual(categories.map((card: any) => [card.dataset.category, card.dataset.tone]), [['shared', '1']]);
  const preview = categories[0].querySelectorAll('.category-preview')[0];
  assert.deepEqual(preview.children.map((child: any) => child.className), ['bi bi-star']);
  categories[0].click();
  const card = groups.querySelectorAll('.site-card')[0];
  assert.equal(card.dataset.tone, '1');
  groups.querySelectorAll('.site-details-action')[0].click();
  const details = page.elements['site-details'];
  assert.equal(details.querySelectorAll('.details-card')[0].dataset.tone, '1');

  page.setHomeNetwork(true);
  await page.tickNetwork();
  assert.equal(groups.querySelectorAll('.site-card')[0].dataset.tone, '2');
  assert.equal(details.querySelectorAll('.details-card')[0].dataset.tone, '2');

  page.setHomeNetwork(false);
  await page.tickNetwork();
  assert.equal(groups.querySelectorAll('.site-card')[0].dataset.tone, '1');
  assert.equal(details.querySelectorAll('.details-card')[0].dataset.tone, '1');
});

// @spec CLIENT-041 CLIENT-048
it('runs category navigation with Windows line endings in the client script', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [site('photos', ['media'])] }, { windowsLineEndings: true });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  assert.equal(groups.querySelectorAll('.site-card')[0].dataset.siteId, 'managed:photos');
});

// @spec CLIENT-041 CLIENT-048
it('starts with categories and drills into one list, returning with keyboard focus', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('photos', ['media', 'family']), site('films', ['media']), site('wiki'),
  ] });
  const groups = page.elements['site-groups'];
  const categories = groups.querySelectorAll('.category-card');
  assert.deepEqual(categories.map((card: any) => card.dataset.category), ['media', 'family', 'Other']);
  assert.match(categories[0].textContent, /2 sites/);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(page.elements['header-back'].hidden, true, 'no Back at the catalog root');
  categories[1].click();
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:photos']);
  assert.equal(page.activeElement.attributes.id, 'header-back');
  groups.querySelectorAll('.site-details-action')[0].click();
  assert.equal(groups.hidden, true);
  assert.equal(page.activeElement.attributes.id, 'header-back');
  page.elements['header-back'].click();
  assert.equal(groups.hidden, false);
  assert.equal(page.activeElement.dataset.siteId, 'managed:photos');
  page.elements['header-back'].click();
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(page.activeElement.dataset.category, 'family');
});

// @spec CLIENT-048
it('refresh preserves valid selections and returns to a valid parent when membership changes', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [site('photos', ['media']), site('films', ['media'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['site-details'].hidden, false);
  page.setManifest({ name: 'Digital Fortress', sites: [site('photos', ['family']), site('films', ['media'])] });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['site-details'].hidden, true);
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:films']);
  page.setManifest({ name: 'Digital Fortress', sites: [site('photos', ['family'])] });
  await page.elements['refresh-button'].click();
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(groups.querySelectorAll('.category-card')[0].dataset.category, 'family');
  groups.querySelectorAll('.category-card')[0].click();
  await page.elements['signout-button'].click();
  await page.showDigitalFortress('https://digital-fortress.example');
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
});

// @spec CLIENT-049
it('platform back walks details, category list, and categories before leaving the app', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [site('photos', ['media']), site('films', ['family'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[1].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['site-details'].hidden, true);
  assert.equal(groups.hidden, false);
  assert.equal(page.activeElement.dataset.siteId, 'managed:films');
  assert.equal(await page.platformBack(), true);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(page.activeElement.dataset.category, 'family');
  assert.equal(await page.platformBack(), false);

  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  page.elements['header-back'].click();
  assert.equal(await page.platformBack(), true);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-049
it('platform back returns from Change address and skips steps removed by refresh, sign-out, or saving', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [site('photos', ['media']), site('films', ['media'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  page.setManifest({ name: 'Digital Fortress', sites: [site('films', ['family'])] });
  await page.elements['refresh-button'].click();
  assert.equal(await page.platformBack(), false);

  groups.querySelectorAll('.category-card')[0].click();
  await page.elements['signout-button'].click();
  assert.equal(await page.platformBack(), false);

  page.elements['change-address'].click();
  assert.equal(page.elements['onboarding-view'].hidden, false);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, true);
  assert.equal(page.elements['digital-fortress-view'].hidden, false);
  assert.equal(page.activeElement, page.elements['change-address']);
  assert.equal(await page.platformBack(), false);

  page.elements['change-address'].click();
  await page.showDigitalFortress('https://other.example');
  assert.equal(page.elements['onboarding-view'].hidden, true);
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-041
it('groups sites by category in order of first appearance with Other last', () => {
  const groups = groupSites([
    site('jellyfin', ['media']),
    site('wiki'),
    site('photos', ['media', 'family']),
    site('calendar', ['family']),
  ]);
  assert.deepEqual(groups.map(g => [g.category, g.sites.map(s => s.id)]), [
    ['media', ['jellyfin', 'photos']],
    ['family', ['photos', 'calendar']],
    ['Other', ['wiki']],
  ]);
});

// @spec CLIENT-093
it('uses categories automatically only for more than eight distinct sites unless a layout is forced', () => {
  const sites = (count: number) => Array.from({ length: count }, (_, i) => site(`s${i}`, ['media']));
  assert.equal(usesCategories(sites(8), 'automatic'), false);
  assert.equal(usesCategories(sites(9), 'automatic'), true);
  assert.equal(usesCategories([...sites(8), site('s0', ['family'])], 'automatic'), false, 'duplicate IDs count once');
  assert.equal(usesCategories(sites(1), 'categories'), true);
  assert.equal(usesCategories(sites(20), 'all'), false);
});

// @spec CLIENT-093
it('lists each site once alphabetically with the tone of its first category', () => {
  const listed = allSites([site('zeta', ['media']), site('Alpha', ['family', 'media']), site('beta'), site('zeta', ['family'])]);
  assert.deepEqual(listed.map(({ site, tone }) => [site.id, tone]), [['Alpha', '2'], ['beta', '3'], ['zeta', '1']]);
});

// @spec CLIENT-061 CLIENT-077 CLIENT-093 CLIENT-094
it('shows small visible catalogs as one Sites list and larger ones as categories without a saved choice', async () => {
  const many = (count: number) => Array.from({ length: count }, (_, i) => site(`site-${i + 1}`, [i % 2 ? 'odd' : 'even']));
  const page = await catalogPage({ sites: [site('wiki'), site('photos', ['media', 'family']), site('films', ['media'])] }, { browse: null });
  const { elements } = page;
  const groups = elements['site-groups'];
  assert.equal(elements['browse-sites-automatic'].checked, true);
  assert.equal(elements['browse-sites-status'].hidden, true);
  assert.equal(groups.querySelectorAll('.category-card').length, 0);
  assert.match(groups.textContent, /^Sites/);
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => [card.dataset.siteId, card.dataset.tone]),
    [['managed:films', '1'], ['managed:photos', '1'], ['managed:wiki', '3']]);

  page.setManifest({ sites: many(9) });
  await elements['refresh-button'].click();
  assert.deepEqual(groups.querySelectorAll('.category-card').map((card: any) => card.dataset.category), ['even', 'odd']);

  page.setManifest({ sites: [...many(8), site('offline', ['odd'], { isAvailable: false })] });
  await elements['refresh-button'].click();
  assert.equal(groups.querySelectorAll('.category-card').length, 2);
  await elements['hide-offline-apps'].change(true);
  assert.equal(groups.querySelectorAll('.category-card').length, 0);
  assert.equal(groups.querySelectorAll('.site-card').length, 8);

  page.setManifest({ sites: [...many(8), site('internal', ['odd'], { isInternal: true })] });
  page.setHomeNetwork(false);
  await elements['refresh-button'].click();
  await page.tickNetwork();
  assert.equal(groups.querySelectorAll('.category-card').length, 0, 'hidden internal sites are not counted');
});

// @spec CLIENT-094
it('remembers the Browse sites choice and reports invalid or unavailable storage', async () => {
  const manifest = { sites: [site('photos', ['media']), site('films', ['family'])] };
  const page = await catalogPage(manifest, { browse: null });
  const groups = page.elements['site-groups'];
  await page.elements['browse-sites-categories'].change(true);
  assert.equal(page.storage.get('browseSites'), 'categories');
  assert.equal(groups.querySelectorAll('.category-card').length, 2);
  const restored = await catalogPage(manifest, { storage: page.storage });
  assert.equal(restored.elements['browse-sites-categories'].checked, true);
  assert.equal(restored.elements['site-groups'].querySelectorAll('.category-card').length, 2);

  await page.elements['browse-sites-all'].change(true);
  assert.equal(page.storage.get('browseSites'), 'all');
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:films', 'managed:photos']);

  const invalid = await catalogPage(manifest, { storage: new Map([['browseSites', 'Frequency']]) });
  assert.equal(invalid.elements['browse-sites-automatic'].checked, true);
  assert.equal(invalid.elements['browse-sites-status'].hidden, false);
  assert.match(invalid.elements['browse-sites-status'].textContent, /Invalid Browse sites preference/);
  assert.equal(invalid.elements['site-groups'].querySelectorAll('.site-card').length, 2);

  const failing = await catalogPage(manifest, { browse: null, storageError: new Error('Storage unavailable') });
  assert.match(failing.elements['browse-sites-status'].textContent, /Could not restore Browse sites: .*Storage unavailable/);
  await failing.elements['browse-sites-categories'].change(true);
  assert.match(failing.elements['browse-sites-status'].textContent, /Could not remember Browse sites: .*Storage unavailable/);
  assert.equal(failing.elements['site-groups'].querySelectorAll('.category-card').length, 2);
});

// @spec CLIENT-048 CLIENT-049 CLIENT-093 CLIENT-094
it('keeps open details across layout changes and returns to the all-sites list without a category step', async () => {
  const page = await catalogPage({ sites: [site('photos', ['media']), site('films', ['family'])] });
  const { elements } = page;
  const groups = elements['site-groups'];
  groups.querySelectorAll('.category-card')[1].click();
  groups.querySelectorAll('.site-details-action')[0].click();
  await elements['settings-button'].click();
  await elements['browse-sites-all'].change(true);
  assert.equal(await page.platformBack(), true);
  assert.equal(elements['settings-panel'].hidden, true);
  assert.equal(elements['site-details'].hidden, false, 'Back from Settings keeps the open site');
  assert.match(elements['site-details'].textContent, /films/);
  assert.equal(await page.platformBack(), true);
  assert.equal(elements['site-details'].hidden, true);
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:films', 'managed:photos']);
  assert.equal(page.activeElement.dataset.siteId, 'managed:films');
  assert.equal(await page.platformBack(), false, 'the discarded category step is not revisited');

  groups.querySelectorAll('.site-details-action')[1].click();
  elements['header-back'].click();
  assert.equal(elements['site-details'].hidden, true);
  assert.equal(page.activeElement.dataset.siteId, 'managed:photos');
  assert.equal(await page.platformBack(), false);

  groups.querySelectorAll('.site-details-action')[0].click();
  await elements['settings-button'].click();
  await elements['browse-sites-categories'].change(true);
  elements['header-back'].click();
  await settle();
  assert.equal(elements['site-details'].hidden, true, 'switching to categories returns to the chooser');
  assert.equal(groups.querySelectorAll('.category-card').length, 2);
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-048 CLIENT-093 CLIENT-094
it('keeps visible details when Automatic switches to categories and backs to the category chooser', async () => {
  const initialSites = Array.from({ length: 8 }, (_, index) =>
    site(`site-${index + 1}`, [index % 2 ? 'odd' : 'even']));
  const page = await catalogPage({ sites: initialSites }, { browse: null });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.site-details-action')[0].click();
  await page.emit('session-view', {
    revision: 100,
    status: 'upToDate',
    manifest: { sites: [...initialSites, site('ninth', ['Other'])] },
  });

  assert.equal(page.elements['site-details'].hidden, false);
  assert.match(page.elements['site-details'].textContent, /site-1/);
  assert.equal(page.activeElement.attributes.id, 'header-back');
  assert.equal(groups.querySelectorAll('.category-card').length, 3);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['site-details'].hidden, true);
  assert.equal(page.activeElement.className, 'category-card');
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-048 CLIENT-093 CLIENT-094
it('keeps details and focuses the Back control when Automatic switches to all sites', async () => {
  const sites = Array.from({ length: 9 }, (_, index) =>
    site(`site-${index + 1}`, [index % 2 ? 'odd' : 'even']));
  const page = await catalogPage({ sites }, { browse: null });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action')[0].click();

  await page.emit('session-view', {
    revision: 100,
    status: 'upToDate',
    manifest: { sites: sites.slice(0, 8) },
  });

  assert.equal(page.elements['site-details'].hidden, false);
  assert.equal(page.activeElement.attributes.id, 'header-back');
  assert.equal(groups.querySelectorAll('.category-card').length, 0);
  assert.equal(await page.platformBack(), true);
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), sites.slice(0, 8).map((item: any) => `managed:${item.id}`));
});

// @spec CLIENT-094
it('keeps the Browse sites choice available for an empty catalog', async () => {
  const page = await catalogPage({ sites: [] }, { browse: null });
  await page.elements['settings-button'].click();
  assert.equal(page.elements['settings-panel'].hidden, false);
  await page.elements['browse-sites-all'].change(true);
  assert.equal(page.storage.get('browseSites'), 'all');
  assert.match(page.elements['site-groups'].textContent, /No sites are available/);
});

// @spec CLIENT-042
it('accepts only bootstrap icon classes and falls back to bi-globe', () => {
  assert.equal(iconClass('bi bi-headphones'), 'bi bi-headphones');
  assert.equal(iconClass('bi-film'), 'bi bi-film');
  for (const icon of [undefined, '', 'fa fa-film', 'bi bi-Film', 'bi-x" onclick="', 'bi bi-<b>']) {
    assert.equal(iconClass(icon), 'bi bi-globe', String(icon));
  }
});

// @spec CLIENT-042
it('labels private and internal sites', () => {
  assert.deepEqual(badges(site('a', [], { isPrivate: true, isInternal: true })), ['Private', 'Internal']);
  assert.deepEqual(badges(site('a')), []);
});

// @spec CLIENT-043 CLIENT-044
it('treats only http and https as web links', () => {
  assert.equal(isWebUrl('https://media.example'), true);
  assert.equal(isWebUrl('http://media.example/x'), true);
  for (const url of [undefined, '', 'javascript:alert(1)', 'mailto:a@b', 'relative/path', 'plex://x']) {
    assert.equal(isWebUrl(url), false, String(url));
  }
});

// @spec CLIENT-049
it('treats only absolute HTTPS URLs without user information as embedded sites', () => {
  assert.equal(isHttpsUrl('https://media.example/watch'), true);
  for (const url of [
    'http://media.example', 'https:media.example', 'https://user@media.example',
    'javascript:alert(1)', 'relative/path', undefined,
  ]) {
    assert.equal(isHttpsUrl(url), false, String(url));
  }
});

// @spec CLIENT-045
it('lists only apps for the current platform with safe actions', () => {
  const apps = [
    { name: 'Droid', scheme: 'abs://', store: 'Google', storeId: 'https://play.google.com/x' },
    { name: 'Win', scheme: 'win://', store: 'microsoft', storeId: '9NBLGGH' },
    { name: 'Win2', scheme: 'javascript:alert(1)', store: 'windows', storeId: 'https://apps.microsoft.com/x' },
    { name: 'Tux', scheme: 'tux://', store: 'linux', storeId: 'https://flathub.org/x' },
    { name: 'Mac', scheme: 'mac://', store: 'apple', storeId: 'https://apps.apple.com/x' },
  ];
  assert.deepEqual(appsFor(apps, 'android'), [
    { name: 'Droid', store: 'Google', scheme: 'abs://', storeId: 'https://play.google.com/x', launch: 'abs://', storeUrl: 'https://play.google.com/x' },
  ]);
  assert.deepEqual(appsFor(apps, 'windows'), [
    { name: 'Win', store: 'microsoft', scheme: 'win://', storeId: '9NBLGGH', launch: 'win://', storeUrl: null },
    { name: 'Win2', store: 'windows', scheme: 'javascript:alert(1)', storeId: 'https://apps.microsoft.com/x', launch: null, storeUrl: 'https://apps.microsoft.com/x' },
  ]);
  assert.deepEqual(appsFor(apps, 'linux').map(a => a.name), ['Tux']);
  assert.deepEqual(appsFor(apps, 'macos'), []);
  assert.equal(appsFor([
    { name: 'Bad store', scheme: 'player://', store: 'google', storeId: 'https://user@store.example/app' },
  ], 'android')[0].storeUrl, null);
});

// @spec CLIENT-090 CLIENT-091 CLIENT-092
it('launches registered apps and routes sites without matching apps by URL scheme', async () => {
  const page = await catalogPage({ name: 'Digital Fortress', sites: [
    site('single', ['Tools'], { apps: [
      { name: 'Player', scheme: 'player://open', store: 'Google', storeId: 'https://store.example/player' },
    ] }),
    site('secure-web', ['Tools'], { url: 'https://media.example/watch' }),
    site('plain-web', ['Tools'], { url: 'http://legacy.example/watch' }),
    site('invalid-web', ['Tools'], { url: 'ftp://legacy.example/watch' }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  const card = (siteId: string) => groups.querySelectorAll('.site-card').find((item: any) => item.dataset.siteId === `managed:${siteId}`);
  const details = (siteId: string) => groups.querySelectorAll('.site-details-action').find((item: any) => item.dataset.siteId === `managed:${siteId}`);

  await card('single').click();
  const args = page.calls.find(call => call.command === 'launch_site_app').args;
  assert.deepEqual(Object.keys(args), ['siteId', 'appName', 'store', 'scheme', 'storeId']);
  assert.deepEqual({ ...args }, {
    siteId: 'managed:single', appName: 'Player', store: 'Google', scheme: 'player://open',
    storeId: 'https://store.example/player',
  });
  assert.equal(page.elements['site-details'].hidden, true);

  await card('secure-web').click();
  assert.equal(page.calls.at(-1).command, 'open_site_in_app');
  assert.deepEqual({ ...page.calls.at(-1).args }, { siteId: 'managed:secure-web' });
  await card('plain-web').click();
  assert.equal(page.calls.at(-1).command, 'open_site_in_browser');
  assert.deepEqual({ ...page.calls.at(-1).args }, { siteId: 'managed:plain-web' });
  await card('invalid-web').click();
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /no available launch destination/i);

  await details('secure-web').click();
  assert.equal(page.elements['site-details'].hidden, false);
  assert.equal(page.activeElement.attributes.id, 'header-back');
  await page.elements['header-back'].click();
  assert.equal(page.activeElement, details('secure-web'));
});

// @spec CLIENT-090 CLIENT-092
it('provides an accessible app chooser with enabled-choice focus and launch focus restoration', async () => {
  const page = await catalogPage({ sites: [
    site('multiple', ['Tools'], { apps: [
      { name: 'Unavailable', scheme: 'javascript:alert(1)', store: 'google', storeId: 'http://store.example/app' },
      { name: 'Reader', scheme: 'reader://open', store: 'google', storeId: 'https://store.example/reader' },
    ] }),
    site('no-destination', ['Tools'], { apps: [
      { name: 'Bad one', scheme: 'javascript:alert(1)', store: 'google', storeId: '' },
      { name: 'Bad two', scheme: 'file:///open', store: 'google', storeId: 'ftp://store.example/app' },
    ] }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  const card = (siteId: string) => groups.querySelectorAll('.site-card').find((item: any) => item.dataset.siteId === `managed:${siteId}`);
  const chooser = page.elements['app-chooser'];

  await card('multiple').click();
  assert.equal(chooser.attributes.role, 'dialog');
  assert.equal(chooser.attributes['aria-modal'], 'true');
  assert.equal(chooser.attributes['aria-labelledby'], 'app-chooser-title');
  const choices = chooser.querySelectorAll('.app-choice');
  assert.equal(choices.length, 2);
  assert.equal(choices[0].disabled, true);
  assert.equal(page.activeElement, choices[1]);
  const cancel = chooser.querySelectorAll('.app-chooser-cancel')[0];
  chooser.listeners.keydown({ key: 'Tab', shiftKey: true, preventDefault() {} });
  assert.equal(page.activeElement, cancel);
  chooser.listeners.keydown({ key: 'Tab', shiftKey: false, preventDefault() {} });
  assert.equal(page.activeElement, choices[1]);
  chooser.listeners.keydown({ key: 'Escape', preventDefault() {} });
  assert.equal(chooser.hidden, true);
  assert.equal(page.activeElement, card('multiple'));

  await card('no-destination').click();
  assert.equal(chooser.querySelectorAll('.app-choice').every((choice: any) => choice.disabled), true);
  assert.equal(page.activeElement, chooser.querySelectorAll('.app-chooser-cancel')[0]);
  await chooser.querySelectorAll('.app-chooser-cancel')[0].click();
  assert.equal(page.activeElement, card('no-destination'));

  await card('multiple').click();
  await chooser.querySelectorAll('.app-choice')[1].click();
  assert.equal(chooser.hidden, true);
  assert.deepEqual({ ...page.calls.find(call => call.command === 'launch_site_app').args }, {
    siteId: 'managed:multiple', appName: 'Reader', store: 'google', scheme: 'reader://open',
    storeId: 'https://store.example/reader',
  });
  assert.equal(page.activeElement, card('multiple'));
});

// @spec CLIENT-076 CLIENT-090 CLIENT-091 CLIENT-092
it('keeps offline details available, blocks launch, and reports host launch failures', async () => {
  const page = await catalogPage({ sites: [
    site('offline', ['Tools'], {
      isAvailable: false, url: 'https://offline.example',
      apps: [{ name: 'Player', scheme: 'player://open', store: 'google', storeId: 'https://store.example/player' }],
      usageInstructions: 'Offline guide',
    }),
    site('broken', ['Tools'], {
      apps: [{ name: 'Player', scheme: 'player://open', store: 'google', storeId: '' }],
    }),
  ] }, {
    commands: { launch_site_app: () => { throw new Error('No app handler is available.'); } },
  });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  const offlineCard = groups.querySelectorAll('.site-card').find((card: any) => card.dataset.siteId === 'managed:offline');
  assert.equal(offlineCard.disabled, true);
  await offlineCard.click();
  assert.equal(page.calls.some(call => call.command === 'launch_site_app'), false);

  const offlineDetails = groups.querySelectorAll('.site-details-action').find((action: any) => action.dataset.siteId === 'managed:offline');
  await offlineDetails.click();
  assert.match(page.elements['site-details'].querySelectorAll('.instructions')[0].innerHTML, /Offline guide/);
  assert.equal(page.elements['site-details'].hidden, false);
  await page.elements['header-back'].click();

  const brokenCard = groups.querySelectorAll('.site-card').find((card: any) => card.dataset.siteId === 'managed:broken');
  await brokenCard.click();
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /No app handler is available/);
  assert.equal(page.elements['digital-fortress-banner'].hidden, false);
  assert.equal(page.elements['site-details'].hidden, true);
});

// @spec CLIENT-061 CLIENT-090 CLIENT-092
it('dismisses the chooser when its site becomes hidden and focuses a usable catalog control', async () => {
  const internalSite = site('internal', ['Tools'], { isInternal: true, apps: [
    { name: 'Player', scheme: 'player://open', store: 'google', storeId: 'https://store.example/player' },
    { name: 'Reader', scheme: 'reader://open', store: 'google', storeId: 'https://store.example/reader' },
  ] });
  const page = await catalogPage({ sites: [internalSite] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  await groups.querySelectorAll('.site-card')[0].click();
  assert.equal(page.elements['app-chooser'].hidden, false);

  page.setHomeNetwork(false);
  await page.tickNetwork();
  assert.equal(page.elements['app-chooser'].hidden, true);
  assert.equal(page.calls.some(call => call.command === 'launch_site_app'), false);
  assert.equal(page.activeElement, groups);
});

// @spec CLIENT-040
it('describes each refresh status', () => {
  const now = 1_000_000;
  assert.deepEqual(statusLine({ status: 'refreshing' }, now), { state: 'refreshing', text: 'Refreshing…' });
  assert.deepEqual(statusLine({ status: 'upToDate', refreshedAt: now - 30 }, now), { state: 'ok', text: 'Up to date · updated just now' });
  assert.deepEqual(statusLine({ status: 'offline', refreshedAt: now - 7200 }, now), { state: 'warn', text: 'Offline · updated 2 hours ago' });
  assert.deepEqual(statusLine({ status: 'failed', refreshedAt: now - 120 }, now), { state: 'warn', text: "Couldn't refresh · updated 2 minutes ago" });
  assert.deepEqual(statusLine({ status: 'failed' }, now), { state: 'warn', text: "Couldn't refresh" });
  assert.deepEqual(statusLine({ status: 'signInRequired' }, now), { state: 'error', text: 'Sign-in required' });
});

// @spec CLIENT-080 CLIENT-082
it('describes server unavailability and live reconnection', () => {
  const now = 1_000_000;
  assert.deepEqual(statusLine({ status: 'unavailable' }, now), { state: 'error', text: 'Server unavailable' });
  assert.deepEqual(statusLine({ status: 'upToDate', refreshedAt: now - 30 }, now, 'reconnecting'),
    { state: 'warn', text: 'Up to date · updated just now · Reconnecting…' });
  assert.deepEqual(statusLine({ status: 'upToDate', refreshedAt: now - 30 }, now, 'connected'),
    { state: 'ok', text: 'Up to date · updated just now' });
  assert.deepEqual(statusLine({ status: 'refreshing' }, now, 'reconnecting'), { state: 'refreshing', text: 'Refreshing…' });
});

// @spec CLIENT-101 CLIENT-102
it('describes stale catalogs in the connectivity banner', () => {
  const now = 1_000_000;
  const manifest = { sites: [] };
  assert.deepEqual(connectivityBanner({ status: 'signInRequired', manifest, refreshedAt: now - 7200 }, now), {
    state: 'error', action: 'signIn',
    text: 'Your sign-in expired. Sites may be out of date (updated 2 hours ago).',
  });
  assert.deepEqual(connectivityBanner({ status: 'failed', manifest, refreshedAt: now - 120 }, now, 'reconnecting'), {
    state: 'warn', action: 'retry',
    text: "Couldn't refresh your Digital Fortress. Sites may be out of date (updated 2 minutes ago).",
  });
  assert.deepEqual(connectivityBanner({ status: 'offline', manifest }, now), {
    state: 'warn', action: null, text: "Can't reach your Digital Fortress. Sites may be out of date.",
  });
  assert.deepEqual(connectivityBanner({ status: 'upToDate', manifest, refreshedAt: now - 30 }, now, 'reconnecting'), {
    state: 'warn', action: null,
    text: "Can't reach your Digital Fortress. Sites may be out of date (updated just now). Reconnecting…",
  });
  assert.equal(connectivityBanner({ status: 'refreshing', manifest, refreshedAt: now }, now, 'reconnecting')!.action, null);
  for (const status of ['upToDate', 'refreshing', 'unavailable', 'signedOut'] as const) {
    assert.equal(connectivityBanner({ status, manifest, refreshedAt: now }, now, 'connected'), null, status);
  }
  assert.equal(connectivityBanner({ status: 'signInRequired', manifest: null }, now), null);
});

// @spec CLIENT-101 CLIENT-102 CLIENT-103
it('shows a connectivity banner on the catalog and Settings until the catalog recovers', async () => {
  const offline = site('offline', [], { isAvailable: false });
  const manifest = { name: 'Cached Fortress', sites: [offline] };
  const needsSignIn = () => ({ status: 'signInRequired', manifest, refreshedAt: 1 });
  let signIns = 0;
  const page = await catalogPage(manifest, {
    commands: {
      session_startup: needsSignIn,
      refresh_manifest: needsSignIn,
      sign_in: () => { signIns++; return { status: 'upToDate', manifest }; },
    },
  });
  const { elements } = page;
  const banner = elements['connectivity-banner'];
  const action = elements['connectivity-banner-action'];
  assert.equal(banner.hidden, false);
  assert.equal(banner.attributes['aria-live'], 'polite');
  assert.match(elements['connectivity-banner-text'].textContent, /sign-in expired/);
  assert.equal(action.hidden, false);
  assert.equal(action.textContent, 'Sign in again');
  assert.notEqual(banner, elements['digital-fortress-banner'], 'separate from transient messages');
  elements['site-groups'].querySelectorAll('.category-card')[0].click();
  assert.equal(elements['site-groups'].querySelectorAll('.site-card')[0].dataset.available, 'false', 'last-known availability is kept');

  await elements['settings-button'].click();
  assert.equal(banner.hidden, false, 'banner stays visible on Settings');

  page.setCommand('refresh_manifest', () => ({ status: 'upToDate', manifest, refreshedAt: 2 }));
  await action.click();
  await settle();
  assert.equal(signIns, 1);
  assert.equal(banner.hidden, true, 'banner clears after recovery');

  await page.emit('session-connection', 'reconnecting');
  assert.equal(banner.hidden, false);
  assert.match(elements['connectivity-banner-text'].textContent, /Reconnecting…/);
  assert.equal(action.hidden, true);
  await page.emit('session-connection', 'connected');
  assert.equal(banner.hidden, true);

  await page.emit('session-view', { revision: 200, status: 'failed', manifest, refreshedAt: 2 });
  assert.equal(action.textContent, 'Retry');
  const refreshes = page.calls.filter(call => call.command === 'refresh_manifest').length;
  await action.click();
  await settle();
  assert.equal(page.calls.filter(call => call.command === 'refresh_manifest').length, refreshes + 1);
  assert.equal(banner.hidden, true);

  await page.emit('session-view', { revision: 300, status: 'unavailable', manifest: null });
  assert.equal(banner.hidden, true, 'server unavailability keeps its own state');
});

// @spec CLIENT-104
it('adds off-home-network context only after a completed negative check and updates live', async () => {
  const internal = site('internal', ['local'], { isInternal: true });
  const manifest = { name: 'Cached Fortress', sites: [internal] };
  let resolveInitialCheck!: Settle;
  let notifyCheckStarted!: Settle;
  let firstCheck = true;
  const checkStarted = new Promise(resolve => { notifyCheckStarted = resolve; });
  const page = await catalogPage(manifest, {
    waitForStartup: false,
    homeNetwork: () => {
      if (!firstCheck) return false;
      firstCheck = false;
      notifyCheckStarted();
      return new Promise(resolve => { resolveInitialCheck = resolve; });
    },
    commands: {
      session_startup: () => ({ status: 'offline', manifest, refreshedAt: 1 }),
      refresh_manifest: () => ({ status: 'offline', manifest, refreshedAt: 1 }),
    },
  });
  await checkStarted;
  const text = page.elements['connectivity-banner-text'];
  assert.doesNotMatch(text.textContent, /away from your home network/i);

  resolveInitialCheck(false);
  await page.startup;
  assert.match(text.textContent, /away from your home network/i);
  assert.match(text.textContent, /internal sites may be unreachable/i);

  const offNetworkText = text.textContent;
  page.setHomeNetwork(new Error('interface enumeration failed'));
  await page.tickNetwork();
  assert.equal(text.textContent, offNetworkText, 'a failed check does not change the last completed result');

  let resolveUpdatedCheck!: Settle;
  page.setHomeNetwork(() => new Promise(resolve => { resolveUpdatedCheck = resolve; }));
  await page.emit('session-view', {
    revision: 100,
    status: 'offline',
    manifest: { ...manifest, homeNetworkCidrs: ['192.0.2.0/24'] },
    refreshedAt: 1,
  });
  assert.equal(text.textContent, offNetworkText, 'a changed manifest does not replace the message while its check is pending');

  resolveUpdatedCheck(true);
  await settle();
  assert.doesNotMatch(text.textContent, /away from your home network/i);
  assert.equal(page.elements['connectivity-banner'].hidden, false);
});

// @spec CLIENT-079 CLIENT-080 CLIENT-082 CLIENT-083
it('applies newer live catalog views, hides unavailable catalogs, and keeps only valid navigation', async () => {
  const media = site('media', ['Entertainment']);
  const books = site('books', ['Entertainment']);
  const page = await catalogPage({ name: 'Home', sites: [media, books] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-details-action').find((card: any) => card.dataset.siteId === 'managed:media').click();
  assert.equal(page.elements['site-details'].hidden, false);

  await page.emit('session-connection', 'reconnecting');
  assert.match(page.elements['refresh-status'].textContent, /Reconnecting/);
  await page.emit('session-connection', 'connected');
  assert.doesNotMatch(page.elements['refresh-status'].textContent, /Reconnecting/);

  await page.emit('session-view', { revision: 100, status: 'upToDate', manifest: { name: 'Home', sites: [media, books, site('new', ['Tools'])] } });
  assert.equal(page.elements['site-details'].hidden, false, 'open details survive an unrelated addition');

  await page.emit('session-view', { revision: 101, status: 'upToDate', manifest: { name: 'Home', sites: [books] } });
  assert.equal(page.elements['site-details'].hidden, true, 'details close when the site is removed');
  assert.deepEqual(groups.querySelectorAll('.site-card').map((card: any) => card.dataset.siteId), ['managed:books']);

  await page.emit('session-view', { revision: 102, status: 'unavailable', manifest: null });
  assert.equal(page.elements['refresh-status'].textContent, 'Server unavailable');
  assert.deepEqual(groups.querySelectorAll('.site-card'), []);
  assert.deepEqual(groups.querySelectorAll('.category-card'), []);
  assert.match(groups.textContent, /temporarily unavailable/);
  assert.equal(page.elements['refresh-button'].disabled, false, 'manual refresh stays available');

  await page.emit('session-view', { revision: 103, status: 'upToDate', manifest: { name: 'Home', sites: [media] } });
  assert.deepEqual(groups.querySelectorAll('.category-card').map((card: any) => card.dataset.category), ['Entertainment']);
});

// @spec CLIENT-081
it('ignores live views after sign-out', async () => {
  const page = await catalogPage({ name: 'Home', sites: [site('media', ['Entertainment'])] });
  await page.elements['signout-button'].click();
  await settle();
  await page.emit('session-view', { revision: 100, status: 'upToDate', manifest: { name: 'Home', sites: [site('media', ['Entertainment'])] } });
  assert.equal(page.elements['signin-panel'].hidden, false);
  assert.equal(page.elements['sites-panel'].hidden, true);
});

// @spec CLIENT-084
it('ignores a delayed refresh response older than a pushed unavailable view', async () => {
  const page = await catalogPage({ name: 'Home', sites: [site('media', ['Entertainment'])] });
  let resolveRefresh!: Settle;
  page.setCommand('refresh_manifest', () => new Promise(resolve => { resolveRefresh = resolve; }));
  const refresh = page.elements['refresh-button'].click();
  await settle();

  await page.emit('session-view', { revision: 100, status: 'unavailable', manifest: null });
  resolveRefresh({ revision: 99, status: 'upToDate', manifest: { name: 'Stale', sites: [site('stale')] } });
  await refresh;

  assert.equal(page.elements['refresh-status'].textContent, 'Server unavailable');
  assert.match(page.elements['site-groups'].textContent, /temporarily unavailable/);
  assert.deepEqual(page.elements['site-groups'].querySelectorAll('.site-card'), []);
});

// @spec CLIENT-113
it('keeps unchanged saved categories exactly and splits edited category text', () => {
  const saved = ['Food, Drinks', 'Tools'];
  assert.deepEqual(categoriesForSave('Food, Drinks, Tools', saved), saved);
  assert.deepEqual(categoriesForSave('Food, Tools ,', saved), ['Food', 'Tools']);
  assert.deepEqual(categoriesForSave('', []), []);
});

const privateCatalog = { name: 'Digital Fortress', sites: [site('public', ['Tools']), site('secret', ['Tools'], { isPrivate: true })] };
const cardIds = (page: any) => page.elements['site-groups'].querySelectorAll('.site-card').map((card: any) => card.dataset.siteId);

// @spec CLIENT-148 CLIENT-149
it('acknowledges the normal Android frame only after hiding private content and Settings', async () => {
  const frames: { revision: number; cards: string[]; settingsHidden: boolean }[] = [];
  let page: Awaited<ReturnType<typeof catalogPage>> | undefined;
  page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    finish_private_preview: (args: { revision: number }) => {
      if (!page) return;
      frames.push({ revision: args.revision, cards: cardIds(page), settingsHidden: page.elements['settings-panel'].hidden });
    },
  } });
  await page.tapBrand(5);
  frames.length = 0;
  await page.elements['settings-button'].click();
  await page.tapBrand(5);
  assert.equal(frames.length, 1);
  assert.ok(Number.isSafeInteger(frames[0].revision));
  assert.deepEqual(frames[0].cards, ['managed:public']);
  assert.equal(frames[0].settingsHidden, true);
});

// @spec CLIENT-149
it('reports failed preview release and retries it on Refresh without restoring private mode', async () => {
  let failRelease = false;
  let releases = 0;
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    finish_private_preview: () => {
      releases++;
      if (failRelease) throw new Error('Native preview release failed');
    },
  } });
  await page.tapBrand(5);
  releases = 0;
  failRelease = true;
  await page.tapBrand(5);
  assert.equal(releases, 1);
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /Native preview release failed.*Refresh/);
  failRelease = false;
  await page.elements['refresh-button'].click();
  await settle();
  assert.equal(releases, 2);
});

// @spec CLIENT-148 CLIENT-149
it('does not expose private sites when native protection rejects entry', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    set_private_mode: () => { throw new Error('Could not protect the Android preview'); },
  } });
  await page.tapBrand(5);
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.elements['private-mode-label'].hidden, true);
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /Could not protect the Android preview/);
});

// @spec CLIENT-149
it('acknowledges the signed-out Android frame after private sign-out', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  await page.tapBrand(5);
  page.calls.length = 0;
  await page.elements['signout-button'].click();
  await settle();
  const release = page.calls.findIndex(call => call.command === 'finish_private_preview');
  assert.ok(release > page.calls.findIndex(call => call.command === 'sign_out'));
  assert.equal(page.elements['sites-panel'].hidden, true);
  assert.equal(page.elements['signin-panel'].hidden, false);
});

// @spec CLIENT-146 CLIENT-149
it('removes private tab-overview content before releasing the Android preview', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  await page.tapBrand(5);
  page.setCommand('get_embedded_tabs', () => ({
    tabs: [{ id: 'managed:secret', siteName: 'Private website' }], selectedId: 'managed:secret',
  }));
  await page.tickNetwork();
  await page.elements['catalog-tabs'].children[0].click();
  let releasedTabs: string | undefined;
  page.setCommand('finish_private_preview', () => {
    releasedTabs = page.elements['catalog-tabs'].textContent;
  });
  page.setCommand('get_embedded_tabs', () => ({ tabs: [], selectedId: null }));
  await page.elements['private-mode-label'].click();
  await settle();
  assert.notEqual(releasedTabs, undefined);
  assert.doesNotMatch(releasedTabs!, /Private website/);
  assert.deepEqual(cardIds(page), ['managed:public']);
});

// @spec CLIENT-149
it('clears private-mode error text before acknowledging the normal Android frame', async () => {
  const page = await catalogPage({
    ...privateCatalog,
    sites: privateCatalog.sites.map(candidate => ({ ...candidate, url: 'https://media.example.com' })),
  }, { browse: 'all' });
  await page.tapBrand(5);
  page.setCommand('open_site_in_app', () => { throw new Error('Private website destination failed'); });
  await page.elements['site-groups'].querySelectorAll('.site-card')[1].click();
  await settle();
  assert.match(page.elements['digital-fortress-banner-text'].textContent, /Private website destination/);
  let releasedBanner: { hidden: boolean; text: string } | undefined;
  page.setCommand('finish_private_preview', () => {
    releasedBanner = {
      hidden: page.elements['digital-fortress-banner'].hidden,
      text: page.elements['digital-fortress-banner-text'].textContent,
    };
  });
  await page.elements['private-mode-label'].click();
  await settle();
  assert.deepEqual(releasedBanner, { hidden: true, text: '' });
});

// @spec CLIENT-149
it('ignores a private app launch error that arrives after private mode exits', async () => {
  const privateAppCatalog = {
    ...privateCatalog,
    sites: [
      privateCatalog.sites[0],
      site('secret', ['Tools'], {
        isPrivate: true,
        apps: [{ name: 'Private Player', scheme: 'player://open', store: 'google', storeId: 'https://store.example/player' }],
      }),
    ],
  };
  let rejectLaunch: ((error: Error) => void) | undefined;
  const page = await catalogPage(privateAppCatalog, { browse: 'all', commands: {
    launch_site_app: () => new Promise((_resolve, reject) => { rejectLaunch = reject; }),
  } });
  await page.tapBrand(5);
  page.elements['site-groups'].querySelectorAll('.site-card')[1].click();
  await settle();
  assert.ok(rejectLaunch);
  await page.tapBrand(5);
  assert.equal(page.elements['digital-fortress-banner'].hidden, true);
  rejectLaunch(new Error('Could not launch Private Player for secret.'));
  await settle();
  assert.equal(page.elements['digital-fortress-banner'].hidden, true);
  assert.doesNotMatch(page.elements['digital-fortress-banner-text'].textContent, /Private Player|secret/);
});

// @spec CLIENT-149
it('does not republish a private tab snapshot that resolves after private-mode exit', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  await page.tapBrand(5);
  let resolveTabs: (value: unknown) => void = () => { throw new Error('No tab poll started'); };
  page.setCommand('get_embedded_tabs', () => new Promise(resolve => { resolveTabs = resolve; }));
  const poll = page.tickNetwork();
  await settle();
  const exit = page.elements['private-mode-label'].click();
  await settle();
  resolveTabs({ tabs: [{ id: 'managed:secret', siteName: 'Private website' }], selectedId: 'managed:secret' });
  await Promise.all([exit, poll]);
  assert.doesNotMatch(page.elements['catalog-tabs'].textContent, /Private website/);
});

// @spec CLIENT-149
it('offers a visible preview-release retry even after sign-out hides Settings', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  await page.tapBrand(5);
  page.setCommand('finish_private_preview', () => { throw new Error('Preview release failed'); });
  await page.elements['signout-button'].click();
  await settle();
  const retry = page.elements['digital-fortress-banner-cancel'];
  assert.equal(retry.hidden, false);
  assert.equal(retry.textContent, 'Retry preview protection');
  page.setCommand('finish_private_preview', () => {});
  await retry.click();
  await settle();
  assert.equal(page.elements['digital-fortress-banner'].hidden, true);
});

// @spec CLIENT-147
it('does not add Android preview commands to desktop private-mode transitions', async () => {
  const page = await catalogPage(privateCatalog, { commands: { platform: () => 'linux' } });
  await page.tapBrand(5);
  await page.elements['private-mode-label'].click();
  assert.ok(!page.calls.some(call => call.command === 'finish_private_preview'));
});

// @spec CLIENT-136 CLIENT-137 CLIENT-138
it('reveals private sites only after five brand taps and announces each change', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.elements['private-mode-label'].hidden, true);

  await page.tapBrand(4);
  await page.advance(3_100);
  await page.tapBrand(1);
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 0);

  await page.tapBrand(4);
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
  assert.deepEqual(page.calls.filter(call => call.command === 'set_private_mode').map(call => call.args.enabled), [true]);
  assert.equal(page.elements['private-mode-label'].hidden, false);
  assert.equal(page.elements['private-mode-status'].textContent, 'Private mode on');
  assert.equal(page.elements['app-header'].dataset.private, 'true');
  assert.ok(page.elements['site-groups'].querySelectorAll('.site-card')[1].textContent.includes('Private'));

  await page.tapBrand(5);
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.elements['private-mode-label'].hidden, true);
  assert.equal(page.elements['private-mode-status'].textContent, 'Private mode off');
});

// @spec CLIENT-136
it('filters private sites from category counts and cards while inactive', async () => {
  const page = await catalogPage(privateCatalog);
  const categories = page.elements['site-groups'].querySelectorAll('.category-card');
  assert.equal(categories.length, 1);
  assert.match(categories[0].textContent, /1 site\b/);
  categories[0].click();
  await settle();
  assert.deepEqual(cardIds(page), ['managed:public']);
  await page.tapBrand(5);
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
  assert.match(page.elements['site-groups'].querySelectorAll('.site-card')[0].textContent, /public/);
});

// @spec CLIENT-137
it('ignores the private gesture on the sign-in panel, in the tab overview, and while a website is shown', async () => {
  let viewerVisible = false;
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:public', siteName: 'Public' }], selectedId: 'managed:public', viewerVisible }),
  } });
  await page.tickNetwork();
  await page.tapBrand(4);
  await page.elements['catalog-tabs'].children[0].click();
  await page.tapBrand(1);
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 0);
  await page.elements['catalog-tabs'].children[1].children[0].click();
  await page.tapBrand(4);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 0);
  await page.tapBrand(1);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 1);

  viewerVisible = true;
  await page.tickNetwork();
  await page.tapBrand(5);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 1);

  viewerVisible = false;
  await page.tickNetwork();
  await page.elements['signout-button'].click();
  await settle();
  await page.tapBrand(5);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 1);
});

// @spec CLIENT-137
it('toggles private mode with Ctrl+Shift+P on desktop only', async () => {
  for (const platform of ['linux', 'windows']) {
    const desktop = await catalogPage(privateCatalog, { browse: 'all', commands: { platform: () => platform } });
    await desktop.key({ key: 'N', ctrlKey: true, shiftKey: true });
    assert.deepEqual(cardIds(desktop), ['managed:public']);
    await desktop.key({ key: 'P', ctrlKey: true, shiftKey: true });
    assert.deepEqual(cardIds(desktop), ['managed:public', 'managed:secret']);
    await desktop.elements['settings-button'].click();
    await desktop.key({ key: 'p', ctrlKey: true, shiftKey: true });
    assert.equal(desktop.elements['private-mode-status'].textContent, 'Private mode off');
  }

  const android = await catalogPage(privateCatalog, { browse: 'all' });
  await android.key({ key: 'P', ctrlKey: true, shiftKey: true });
  assert.deepEqual(cardIds(android), ['managed:public']);
});

// @spec CLIENT-138 CLIENT-140
it('exits private mode from its header button and returns to the top level', async () => {
  const page = await catalogPage(privateCatalog);
  await page.tapBrand(5);
  assert.equal(page.elements['private-mode-label'].attributes['aria-label'], 'Exit private mode');
  page.elements['site-groups'].querySelectorAll('.category-card')[0].click();
  await settle();
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 0);
  await page.elements['settings-button'].click();
  await page.elements['private-mode-label'].click();
  await settle();
  // The host closes every tab as part of leaving private mode.
  const commands = page.calls.map(call => call.command).filter(command => command === 'set_private_mode' || command === 'close_all_embedded_tabs');
  assert.deepEqual(commands, ['set_private_mode', 'set_private_mode']);
  assert.equal(page.elements['settings-panel'].hidden, true);
  assert.equal(page.elements['sites-panel'].hidden, false);
  assert.equal(page.elements['private-mode-label'].hidden, true);
  assert.equal(page.activeElement, page.elements['brand-mark']);
  assert.equal(page.elements['site-groups'].querySelectorAll('.category-card').length, 1);
  assert.match(page.elements['site-groups'].querySelectorAll('.category-card')[0].textContent, /1 site\b/);
  assert.ok(!page.calls.some(call => call.command === 'sign_out'));
});

// @spec CLIENT-141
it('ends private mode after five idle minutes, excluding time spent in a website', async () => {
  let viewerVisible = false;
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [], selectedId: null, viewerVisible }),
  } });
  await page.tapBrand(5);
  viewerVisible = true;
  for (let minute = 0; minute < 10; minute++) {
    await page.tickNetwork();
    await page.advance(60_000);
  }
  await page.tickNetwork();
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);

  viewerVisible = false;
  await page.tickNetwork();
  await page.advance(4 * 60_000);
  await page.tickNetwork();
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
  await page.key({ key: 'a' });
  await page.advance(4 * 60_000);
  await page.tickNetwork();
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
  await page.advance(60_000);
  await page.foreground();
  await settle();
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.deepEqual(page.calls.filter(call => call.command === 'set_private_mode').map(call => call.args.enabled), [true, false]);
});

// @spec CLIENT-141
it('counts website time toward the private idle limit while the app window is unfocused', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [], selectedId: null, viewerVisible: true, windowFocused: false }),
  } });
  await page.tapBrand(5);
  for (let minute = 0; minute < 6; minute++) {
    await page.tickNetwork();
    await page.advance(60_000);
  }
  await page.tickNetwork();
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.deepEqual(page.calls.filter(call => call.command === 'set_private_mode').map(call => call.args.enabled), [true, false]);
});

// @spec CLIENT-140
it('does not let an older session view restore private mode after it exits', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    set_private_mode: (args: any) => ({ revision: args.enabled ? 100 : 102, privateMode: args.enabled }),
  } });
  await page.tapBrand(5);
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
  await page.tapBrand(5);
  await page.emit('session-view', { revision: 101, status: 'upToDate', manifest: privateCatalog, privateMode: true });
  assert.deepEqual(cardIds(page), ['managed:public']);
  assert.equal(page.elements['private-mode-label'].hidden, true);
  await page.emit('session-view', { revision: 103, status: 'upToDate', manifest: privateCatalog, privateMode: false });
  assert.deepEqual(cardIds(page), ['managed:public']);
});

// @spec CLIENT-140
it('keeps Close all available when only hidden tabs failed to close', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [], selectedId: null, warning: 'A tab could not be closed.', hiddenTabs: true }),
  } });
  await page.tickNetwork();
  const strip = page.elements['catalog-tabs'];
  assert.equal(strip.hidden, false);
  const buttons = strip.children[1].children.filter((child: any) => child.getAttribute('data-tab-action'));
  const action = (name: string) => buttons.find((button: any) => button.getAttribute('data-tab-action') === name);
  assert.equal(action('all').disabled, false);
  assert.equal(action('retry').textContent, 'Retry closing tabs');
  await action('retry').click();
  await settle();
  assert.ok(page.calls.some(call => call.command === 'close_all_embedded_tabs'));
});

// @spec CLIENT-140
it('retries closing tabs before restoring when both actions are pending', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [{ id: 'managed:public', siteName: 'Public' }], selectedId: null, warning: 'Some tabs could not be closed. Busy.', restorationPending: true, closePending: true }),
  } });
  await page.tickNetwork();
  const buttons = page.elements['catalog-tabs'].children[1].children.filter((child: any) => child.getAttribute('data-tab-action'));
  const retry = buttons.find((button: any) => button.getAttribute('data-tab-action') === 'retry');
  assert.equal(retry.textContent, 'Retry closing tabs');
  await retry.click();
  await settle();
  assert.ok(page.calls.some(call => call.command === 'close_all_embedded_tabs'));
  assert.ok(!page.calls.some(call => call.command === 'restore_embedded_tabs'));
  assert.ok(!page.calls.some(call => call.command === 'save_embedded_tabs'));
});

// @spec CLIENT-137
it('allows the private gesture in Settings after returning from a website', async () => {
  let viewerVisible = true;
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    get_embedded_tabs: () => ({ tabs: [], selectedId: null, viewerVisible }),
  } });
  await page.tickNetwork();
  viewerVisible = false;
  await page.elements['settings-button'].click();
  await settle();
  await page.tickNetwork();
  await page.tapBrand(5);
  assert.equal(page.calls.filter(call => call.command === 'set_private_mode').length, 1);
});

// @spec CLIENT-137 CLIENT-140
it('accepts a catalog update computed before a newer private-mode change', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all', commands: {
    set_private_mode: (args: any) => ({ revision: 50, privateMode: args.enabled }),
  } });
  await page.tapBrand(5);
  const updated = { ...privateCatalog, sites: [...privateCatalog.sites, site('added', ['Tools'])] };
  await page.emit('session-view', { revision: 49, status: 'upToDate', manifest: updated, privateMode: false });
  assert.deepEqual(cardIds(page), ['managed:added', 'managed:public', 'managed:secret']);
  assert.equal(page.elements['private-mode-label'].hidden, false);
});

// @spec CLIENT-141
it('treats pointer movement, wheel and scrolling as private-mode activity', async () => {
  const page = await catalogPage(privateCatalog, { browse: 'all' });
  await page.tapBrand(5);
  for (const name of ['pointermove', 'wheel', 'scroll']) {
    await page.advance(4 * 60_000);
    await page.fire(name);
  }
  await page.advance(4 * 60_000);
  await page.foreground();
  await settle();
  assert.deepEqual(cardIds(page), ['managed:public', 'managed:secret']);
});

// @spec CLIENT-137
it('exposes the brand mark as a labeled button for keyboard and assistive technology', async () => {
  const html = await readFile(new URL('../index.html', import.meta.url), 'utf8');
  const tag = html.match(/<[^>]+id="brand-mark"[^>]*>/)?.[0] ?? '';
  assert.match(tag, /^<button\b/);
  assert.match(tag, /type="button"/);
  assert.match(tag, /aria-label="Digital Fortress"/);
  assert.doesNotMatch(tag, /aria-hidden/);
});
