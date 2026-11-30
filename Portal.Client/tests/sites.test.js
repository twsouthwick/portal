import assert from 'node:assert/strict';
import { it } from 'node:test';
import { readFile } from 'node:fs/promises';
import { runInNewContext } from 'node:vm';
import { appsFor, badges, categoryTone, groupSites, iconClass, isHttpsUrl, isWebUrl, statusLine } from '../src/sites.js';

const settle = () => new Promise(resolve => setTimeout(resolve));
const site = (id, categories = [], extra = {}) => ({ id, name: id, categories, apps: [], ...extra });

async function catalogPage(manifest, { windowsLineEndings = false } = {}) {
  let activeElement;
  const nodes = [];
  function element(tag = 'div') {
    const node = {
      tag, children: [], dataset: {}, hidden: false, attributes: {}, listeners: {},
      setAttribute(name, value) {
        this.attributes[name] = value;
        if (name.startsWith('data-')) this.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] = value;
      },
      addEventListener(name, handler) { this.listeners[name] = handler; },
      append(...children) { this.children.push(...children); },
      replaceChildren(...children) { this.children = []; this.append(...children); },
      focus() { activeElement = this; },
      click() { return this.listeners.click?.({ currentTarget: this }); },
      get textContent() { return this.text ?? this.children.map(child => typeof child === 'string' ? child : child.textContent).join(''); },
      set textContent(value) { this.text = value; this.children = []; },
      querySelectorAll(selector) {
        const result = [];
        const visit = node => {
          for (const child of node.children) {
            if (typeof child === 'string') continue;
            if (selector.startsWith('.') && child.className?.split(' ').includes(selector.slice(1))) result.push(child);
            visit(child);
          }
        };
        visit(this);
        return result;
      },
      querySelector(selector) {
        const match = /^\[data-site-id="(.*)"\]$/.exec(selector);
        return this.querySelectorAll('.site-card').find(card => card.dataset.siteId === match?.[1]);
      },
    };
    nodes.push(node);
    return node;
  }
  const ids = [
    'onboarding-view', 'portal-view', 'portal-banner', 'portal-banner-text', 'portal-banner-cancel',
    'signin-panel', 'signin-title', 'signin-origin', 'signin-button', 'change-address', 'sites-panel',
    'manifest-name', 'manifest-description', 'refresh-status', 'refresh-button', 'header-signin',
    'signout-button', 'site-groups', 'site-details',
  ];
  const elements = Object.fromEntries(ids.map(id => [id, element()]));
  const calls = [];
  let currentManifest = manifest;
  const entries = [null];
  let entryIndex = 0;
  const windowListeners = {};
  const history = {
    get state() { return entries[entryIndex]; },
    pushState(state) { entries.splice(entryIndex + 1); entries.push(state); entryIndex++; },
    replaceState(state) { entries[entryIndex] = state; },
    go(delta) {
      const next = Math.max(0, Math.min(entries.length - 1, entryIndex + delta));
      if (next === entryIndex) return;
      entryIndex = next;
      setTimeout(() => windowListeners.popstate?.({ state: entries[entryIndex] }));
    },
    back() { this.go(-1); },
  };
  const window = { history, addEventListener(name, handler) { windowListeners[name] = handler; }, __TAURI__: { core: { invoke: async (command, args) => {
    calls.push({ command, args });
    if (command === 'saved_portal_url') return null;
    if (command === 'platform') return 'android';
    if (command === 'sign_out') return { status: 'signedOut', manifest: null };
    if (command === 'open_site_in_app') return undefined;
    if (command === 'session_startup' || command === 'refresh_manifest') {
      return { status: 'upToDate', manifest: currentManifest };
    }
    throw new Error(`Unexpected command: ${command}`);
  } } } };
  const source = await readFile(new URL('../src/portal.js', import.meta.url), 'utf8');
  const script = (windowsLineEndings ? source.replace(/\r?\n/g, '\r\n') : source).replace(/^import .*;\r?\n/gm, '');
  runInNewContext(script, {
    appsFor, badges, categoryTone, groupSites, iconClass, isHttpsUrl, isWebUrl, statusLine,
    URL,
    CSS: { escape: value => value },
    document: {
      getElementById: id => elements[id] ?? nodes.find(node => node.attributes.id === id),
      createElement: element,
      addEventListener() {},
    },
    window,
  });
  await window.portalApp.showPortal('https://portal.example');
  return {
    elements, nodes, calls, showPortal: window.portalApp.showPortal,
    get activeElement() { return activeElement; },
    setManifest(value) { currentManifest = value; },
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

// @spec CLIENT-050
it('offers Open in app only for HTTPS sites and sends the site ID to the host', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [
    site('media', ['Entertainment'], { url: 'https://media.example.com/watch' }),
    site('legacy', ['Entertainment'], { url: 'http://legacy.example.com' }),
    site('malformed', ['Entertainment'], { url: 'https:media.example.com' }),
    site('credentialed', ['Entertainment'], { url: 'https://user@media.example.com' }),
  ] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-card').find(card => card.dataset.siteId === 'media').click();

  const details = page.elements['site-details'];
  const embeddedAction = details.querySelectorAll('.details-open-in-app')[0];
  assert.ok(embeddedAction);
  assert.ok(details.querySelectorAll('.details-open').length);
  await embeddedAction.click();
  const args = page.calls.find(call => call.command === 'open_site_in_app')?.args;
  assert.equal(args?.siteId, 'media');
  assert.equal(Object.keys(args ?? {}).join(','), 'siteId');

  for (const siteId of ['legacy', 'malformed', 'credentialed']) {
    page.nodes.find(node => node.attributes.id === 'details-back').click();
    groups.querySelectorAll('.site-card').find(card => card.dataset.siteId === siteId).click();
    assert.equal(page.elements['site-details'].querySelectorAll('.details-open-in-app').length, 0);
  }
});

// @spec CLIENT-055
it('assigns category tones by display order and repeats after the palette ends', () => {
  assert.deepEqual([0, 1, 5, 6, 7].map(categoryTone), ['1', '2', '6', '1', '2']);
});

// @spec CLIENT-055
it('colors category tiles and their site cards and previews up to three site icons', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [
    site('a', ['media'], { icon: 'bi-film' }), site('b', ['media'], { icon: 'bi-music-note' }),
    site('c', ['media'], { icon: 'bi-camera' }), site('d', ['media'], { icon: 'bi-book' }), site('e', ['family']),
  ] });
  const groups = page.elements['site-groups'];
  const categories = groups.querySelectorAll('.category-card');
  assert.deepEqual(categories.map(card => card.dataset.tone), ['1', '2']);
  const preview = categories[0].querySelectorAll('.category-preview')[0];
  assert.deepEqual(preview.children.map(child => child.className), ['bi bi-film', 'bi bi-music-note', 'bi bi-camera']);
  categories[1].click();
  assert.deepEqual(groups.querySelectorAll('.site-card').map(card => card.dataset.tone), ['2']);
});

// @spec CLIENT-057
it('presents Open site as the primary action and Open in app as secondary', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [site('media', ['media'], { url: 'https://media.example.com' })] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-card')[0].click();
  const details = page.elements['site-details'];
  assert.match(details.querySelectorAll('.details-open')[0].className, /\bprimary-button\b/);
  const inApp = details.querySelectorAll('.details-open-in-app')[0].className;
  assert.match(inApp, /\bsecondary-button\b/);
  assert.doesNotMatch(inApp, /\bprimary-button\b/);
});

// @spec CLIENT-041 CLIENT-048
it('runs category navigation with Windows line endings in the client script', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [site('photos', ['media'])] }, { windowsLineEndings: true });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  assert.equal(groups.querySelectorAll('.site-card')[0].dataset.siteId, 'photos');
});

// @spec CLIENT-041 CLIENT-048
it('starts with categories and drills into one list, returning with keyboard focus', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [
    site('photos', ['media', 'family']), site('films', ['media']), site('wiki'),
  ] });
  const groups = page.elements['site-groups'];
  const categories = groups.querySelectorAll('.category-card');
  assert.deepEqual(categories.map(card => card.dataset.category), ['media', 'family', 'Other']);
  assert.match(categories[0].textContent, /2 sites/);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  categories[1].click();
  assert.deepEqual(groups.querySelectorAll('.site-card').map(card => card.dataset.siteId), ['photos']);
  assert.equal(page.activeElement.attributes.id, 'categories-back');
  groups.querySelectorAll('.site-card')[0].click();
  assert.equal(groups.hidden, true);
  assert.equal(page.activeElement.attributes.id, 'details-back');
  page.nodes.find(node => node.attributes.id === 'details-back').click();
  assert.equal(groups.hidden, false);
  assert.equal(page.activeElement.dataset.siteId, 'photos');
  groups.querySelectorAll('.back-button')[0].click();
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(page.activeElement.dataset.category, 'family');
});

// @spec CLIENT-048
it('refresh preserves valid selections and returns to a valid parent when membership changes', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [site('photos', ['media']), site('films', ['media'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-card')[0].click();
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['site-details'].hidden, false);
  page.setManifest({ name: 'Portal', sites: [site('photos', ['family']), site('films', ['media'])] });
  await page.elements['refresh-button'].click();
  assert.equal(page.elements['site-details'].hidden, true);
  assert.deepEqual(groups.querySelectorAll('.site-card').map(card => card.dataset.siteId), ['films']);
  page.setManifest({ name: 'Portal', sites: [site('photos', ['family'])] });
  await page.elements['refresh-button'].click();
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(groups.querySelectorAll('.category-card')[0].dataset.category, 'family');
  groups.querySelectorAll('.category-card')[0].click();
  await page.elements['signout-button'].click();
  await page.showPortal('https://portal.example');
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
});

// @spec CLIENT-049
it('platform back walks details, category list, and categories before leaving the app', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [site('photos', ['media']), site('films', ['family'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[1].click();
  groups.querySelectorAll('.site-card')[0].click();
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['site-details'].hidden, true);
  assert.equal(groups.hidden, false);
  assert.equal(page.activeElement.dataset.siteId, 'films');
  assert.equal(await page.platformBack(), true);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(page.activeElement.dataset.category, 'family');
  assert.equal(await page.platformBack(), false);

  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-card')[0].click();
  page.nodes.find(node => node.attributes.id === 'details-back').click();
  assert.equal(await page.platformBack(), true);
  assert.equal(groups.querySelectorAll('.site-card').length, 0);
  assert.equal(await page.platformBack(), false);
});

// @spec CLIENT-049
it('platform back returns from Change address and skips steps removed by refresh, sign-out, or saving', async () => {
  const page = await catalogPage({ name: 'Portal', sites: [site('photos', ['media']), site('films', ['media'])] });
  const groups = page.elements['site-groups'];
  groups.querySelectorAll('.category-card')[0].click();
  groups.querySelectorAll('.site-card')[0].click();
  page.setManifest({ name: 'Portal', sites: [site('films', ['family'])] });
  await page.elements['refresh-button'].click();
  assert.equal(await page.platformBack(), false);

  groups.querySelectorAll('.category-card')[0].click();
  await page.elements['signout-button'].click();
  assert.equal(await page.platformBack(), false);

  page.elements['change-address'].click();
  assert.equal(page.elements['onboarding-view'].hidden, false);
  assert.equal(await page.platformBack(), true);
  assert.equal(page.elements['onboarding-view'].hidden, true);
  assert.equal(page.elements['portal-view'].hidden, false);
  assert.equal(page.activeElement, page.elements['change-address']);
  assert.equal(await page.platformBack(), false);

  page.elements['change-address'].click();
  await page.showPortal('https://other.example');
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
  assert.deepEqual(appsFor(apps, 'android'), [{ name: 'Droid', launch: 'abs://', storeUrl: 'https://play.google.com/x' }]);
  assert.deepEqual(appsFor(apps, 'windows'), [
    { name: 'Win', launch: 'win://', storeUrl: null },
    { name: 'Win2', launch: null, storeUrl: 'https://apps.microsoft.com/x' },
  ]);
  assert.deepEqual(appsFor(apps, 'linux').map(a => a.name), ['Tux']);
  assert.deepEqual(appsFor(apps, 'macos'), []);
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
