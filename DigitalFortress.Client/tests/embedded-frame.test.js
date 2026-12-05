import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { it } from 'node:test';
import { runInNewContext } from 'node:vm';

async function framePage({ failure = null, listenFailure = false, loadState = { loading: true, loaded: false } } = {}) {
  const calls = [];
  const nodes = Object.fromEntries(['site-name', 'breadcrumbs', 'frame-back', 'frame-error', 'frame-header', 'frame-loading', 'frame-progress']
    .map(id => [id, {
      textContent: '', hidden: true, disabled: false, listeners: {}, children: [],
      addEventListener(event, handler) { this.listeners[event] = handler; },
      getBoundingClientRect() { return { bottom: 80 }; },
      async click() { await this.listeners.click(); },
      replaceChildren(...children) { this.children = children; },
    }]));
  const observers = [];
  const events = [];
  const handlers = {};
  const timers = [];
  const unload = [];
  let info = { siteName: '<Remote site>', breadcrumbs: ['alpha', 'beta', '…', 'omega'], ...loadState };
  const source = await readFile(new URL('../src/embedded-frame.js', import.meta.url), 'utf8');
  runInNewContext(source, {
    document: {
      getElementById: id => nodes[id],
      createElement: tagName => ({
        tagName, textContent: '', className: '', listeners: {}, attributes: {},
        setAttribute(name, value) { this.attributes[name] = value; },
      }),
      documentElement: {},
    },
    window: {
      __TAURI__: {
        core: { invoke: async (command, args) => {
          calls.push({ command, args });
          if (command === failure) throw new Error('Navigation unavailable');
          if (command === 'embedded_frame_info') return info;
        } },
        event: { listen: async (name, callback) => {
          assert.ok(['embedded-breadcrumbs', 'embedded-loading'].includes(name));
          if (listenFailure) throw new Error('Subscription unavailable');
          if (name === 'embedded-breadcrumbs') events.push(callback);
          handlers[name] = callback;
          return () => {};
        } },
      },
      addEventListener(event, callback) { if (event === 'beforeunload') unload.push(callback); },
      setInterval(callback) { timers.push(callback); return timers.length; },
      clearInterval(id) { timers[id - 1] = null; },
    },
    ResizeObserver: class {
      constructor(callback) { observers.push(callback); }
      observe() {}
    },
  });
  await new Promise(resolve => setTimeout(resolve));
  return { calls, nodes, observers, events, handlers, timers, unload, setInfo(value) { info = value; } };
}

// @spec CLIENT-051 CLIENT-063
it('allows event subscriptions only for the trusted frame', async () => {
  const capability = JSON.parse(await readFile(new URL('../src-tauri/capabilities/embedded-frame.json', import.meta.url)));
  assert.deepEqual(capability.webviews, ['embedded-frame']);
  assert.deepEqual(capability.permissions, ['core:event:allow-listen', 'core:event:allow-unlisten']);
  assert.equal(capability.remote, undefined);
});

// @spec CLIENT-063 CLIENT-066
it('initializes the frame and layout when event subscription fails', async () => {
  const page = await framePage({ listenFailure: true });
  assert.equal(page.nodes['site-name'].textContent, '<Remote site>');
  assert.equal(page.observers.length, 1);
  assert.ok(page.calls.some(call => call.command === 'resize_embedded_site'));
  assert.match(page.nodes['frame-error'].textContent, /Subscription unavailable/);
});

// @spec CLIENT-087
it('refreshes native current-location breadcrumbs for same-document navigation and Back', async () => {
  const page = await framePage();
  for (const path of [['first'], ['first', 'second'], ['first']]) {
    page.setInfo({ siteName: '<Remote site>', breadcrumbs: path, loading: false, loaded: true });
    await page.timers[0]();
    assert.deepEqual(page.nodes.breadcrumbs.children.filter(node => node.tagName === 'li').map(node => node.textContent), path);
  }
  page.unload.forEach(callback => callback());
  assert.equal(page.timers[0], null);
});

// @spec CLIENT-063 CLIENT-064 CLIENT-065
it('shows the host-resolved name and sends Back to the host history action', async () => {
  const page = await framePage();
  assert.equal(page.nodes['site-name'].textContent, '<Remote site>');
  assert.deepEqual(page.nodes.breadcrumbs.children.filter(node => node.tagName === 'li').map(node => node.textContent), ['alpha', 'beta', '…', 'omega']);
  assert.equal(page.nodes.breadcrumbs.children.at(-1).attributes['aria-current'], 'location');
  await page.nodes['frame-back'].click();
  assert.deepEqual(page.calls.map(call => call.command), [
    'embedded_frame_info', 'resize_embedded_site', 'embedded_site_back',
  ]);
  assert.ok(page.calls.every(call => call.command === 'resize_embedded_site' || call.args === undefined));
});

// @spec CLIENT-087 CLIENT-088
it('refreshes non-interactive breadcrumbs from the host without rendering markup', async () => {
  const page = await framePage();
  page.events[0]({ payload: ['new', 'path'] });
  assert.deepEqual(page.nodes.breadcrumbs.children.filter(node => node.tagName === 'li').map(node => node.textContent), ['new', 'path']);
  assert.ok(page.nodes.breadcrumbs.children.filter(node => node.tagName === 'span')
    .every(node => node.attributes['aria-hidden'] === 'true'));
  assert.ok(page.nodes.breadcrumbs.children.filter(node => node.tagName === 'li')
    .every(node => node.listeners.click === undefined));
});

// @spec CLIENT-063 CLIENT-088
it('reserves the measured header height again when the frame is resized', async () => {
  const page = await framePage();
  await page.observers[0]();
  const resize = page.calls.filter(call => call.command === 'resize_embedded_site');
  assert.equal(resize.length, 2);
  assert.equal(resize[1].args.top, 80);
});

// @spec CLIENT-066
it('reports navigation errors and re-enables Back for retry', async () => {
  const page = await framePage({ failure: 'embedded_site_back' });
  await page.nodes['frame-back'].click();
  assert.match(page.nodes['frame-error'].textContent, /Navigation unavailable/);
  assert.equal(page.nodes['frame-error'].hidden, false);
  assert.equal(page.nodes['frame-back'].disabled, false);
});

// @spec CLIENT-097
it('renders a compact header with an icon-only Back and a root marker', async () => {
  const html = await readFile(new URL('../embedded-frame.html', import.meta.url), 'utf8');
  const css = await readFile(new URL('../src/embedded-frame.css', import.meta.url), 'utf8');
  assert.match(html, /<button id="frame-back"[^>]*aria-label="Back"/);
  assert.doesNotMatch(html, /<button id="frame-back"[^>]*>\s*Back\s*</);
  assert.match(html, /aria-hidden="true">·</);
  assert.match(css, /#frame-location\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*2fr\)\s+auto\s+minmax\(0,\s*3fr\)/);
  const page = await framePage();
  page.events[0]({ payload: [] });
  assert.deepEqual(page.nodes.breadcrumbs.children.map(node => node.textContent), ['/']);
});

// @spec CLIENT-095 CLIENT-096
it('shows the spinner until the first load ends, then a progress bar for later loads', async () => {
  const page = await framePage();
  assert.equal(page.nodes['frame-loading'].hidden, false);
  assert.equal(page.nodes['frame-progress'].hidden, true);
  page.handlers['embedded-loading']({ payload: { loading: false, loaded: true } });
  assert.equal(page.nodes['frame-loading'].hidden, true);
  assert.equal(page.nodes['frame-progress'].hidden, true);
  page.handlers['embedded-loading']({ payload: { loading: true, loaded: true } });
  assert.equal(page.nodes['frame-loading'].hidden, true);
  assert.equal(page.nodes['frame-progress'].hidden, false);
  page.handlers['embedded-loading']({ payload: { loading: false, loaded: true } });
  assert.equal(page.nodes['frame-progress'].hidden, true);
});

// @spec CLIENT-095
it('uses host load state when the first load ended before the frame subscribed', async () => {
  const page = await framePage({ loadState: { loading: false, loaded: true } });
  assert.equal(page.nodes['frame-loading'].hidden, true);
  assert.equal(page.nodes['frame-progress'].hidden, true);
  page.setInfo({ siteName: '<Remote site>', breadcrumbs: [], loading: true, loaded: true });
  await page.timers[0]();
  assert.equal(page.nodes['frame-progress'].hidden, false);
});
