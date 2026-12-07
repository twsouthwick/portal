import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { readScript } from './source.ts';
import { it } from 'node:test';
import { runInNewContext } from 'node:vm';

interface FramePageOptions {
  failure?: string | null;
  listenFailure?: boolean;
  loadState?: { loading: boolean; loaded: boolean };
}

// @spec CLIENT-126 CLIENT-127 CLIENT-129
it('offers trusted tab switching, Catalog, and immediate Close all in the viewer', async () => {
  const html = await readFile(new URL('../embedded-frame.html', import.meta.url), 'utf8');
  assert.match(html, /id="frame-tabs"/);
  assert.match(html, /id="frame-catalog"[^>]*aria-label="Catalog"/);
  const page = await framePage();
  const closeAll = page.nodes['frame-tabs'].children[1];
  assert.equal(closeAll.textContent, 'Close all');
  await closeAll.listeners.click();
  assert.ok(page.calls.some(call => call.command === 'close_all_embedded_tabs'));
});

async function framePage({ failure = null, listenFailure = false, loadState = { loading: true, loaded: false } }: FramePageOptions = {}) {
  const calls: { command: string; args: any }[] = [];
  const nodes: Record<string, any> = Object.fromEntries(['site-name', 'frame-divider', 'page-title', 'frame-back', 'frame-home', 'frame-refresh', 'frame-close', 'frame-catalog', 'frame-tabs', 'frame-error', 'frame-header', 'frame-loading', 'frame-progress']
    .map(id => [id, {
      textContent: '', hidden: true, disabled: false, listeners: {} as Record<string, any>, children: [] as unknown[],
      addEventListener(event: string, handler: unknown) { this.listeners[event] = handler; },
      getBoundingClientRect() { return { bottom: 80 }; },
      async click() { await this.listeners.click(); },
      replaceChildren(...children: unknown[]) { this.children = children; },
    }]));
  const observers: any[] = [];
  const events: any[] = [];
  const handlers: Record<string, any> = {};
  const timers: any[] = [];
  const unload: any[] = [];
  let info: unknown = { siteName: '<Remote site>', pageTitle: '<b>Library</b>', ...loadState };
  const helper = (await readScript('../src/open-tabs.ts')).replace(/^import .*;\r?\n/gm, '').replace('export function', 'function');
  const source = helper + '\n' + (await readScript('../src/embedded-frame.ts')).replace(/^import .*;\r?\n/gm, '');
  runInNewContext(source, {
    document: {
      getElementById: (id: string) => nodes[id],
      createElement: (tagName: string) => ({
        tagName, textContent: '', className: '', listeners: {} as Record<string, unknown>, attributes: {} as Record<string, string>,
        setAttribute(name: string, value: string) { this.attributes[name] = value; },
        children: [] as unknown[],
        append(...children: unknown[]) { this.children.push(...children); },
        addEventListener(name: string, handler: unknown) { this.listeners[name] = handler; },
      }),
      documentElement: {},
    },
    window: {
      __TAURI__: {
        core: { invoke: async (command: string, args?: unknown) => {
          calls.push({ command, args });
          if (command === failure) throw new Error('Navigation unavailable');
          if (command === 'embedded_frame_info') return info;
          if (command === 'get_embedded_tabs') return { tabs: [{ id: 'managed:media', siteName: 'Media' }], selectedId: 'managed:media' };
        } },
        event: { listen: async (name: string, callback: unknown) => {
          assert.ok(['embedded-title', 'embedded-loading'].includes(name));
          if (listenFailure) throw new Error('Subscription unavailable');
          if (name === 'embedded-title') events.push(callback);
          handlers[name] = callback;
          return () => {};
        } },
      },
      addEventListener(event: string, callback: unknown) { if (event === 'beforeunload') unload.push(callback); },
      setInterval(callback: unknown) { timers.push(callback); return timers.length; },
      clearInterval(id: number) { timers[id - 1] = null; },
    },
    ResizeObserver: class {
      constructor(callback: unknown) { observers.push(callback); }
      observe() {}
    },
  });
  await new Promise(resolve => setTimeout(resolve));
  return { calls, nodes, observers, events, handlers, timers, unload, setInfo(value: unknown) { info = value; } };
}

// @spec CLIENT-051 CLIENT-063
it('allows event subscriptions only for the trusted frame', async () => {
  const capability = JSON.parse(await readFile(new URL('../src-tauri/capabilities/embedded-frame.json', import.meta.url)) as unknown as string);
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

function shownTitle(page: Awaited<ReturnType<typeof framePage>>) {
  return page.nodes['page-title'].hidden ? null : page.nodes['page-title'].textContent;
}

// @spec CLIENT-087
it('refreshes the host-resolved page title for same-document changes and Back', async () => {
  const page = await framePage();
  for (const title of ['First', 'Second', null, 'First']) {
    page.setInfo({ siteName: '<Remote site>', pageTitle: title, loading: false, loaded: true });
    await page.timers[0]();
    assert.equal(shownTitle(page), title);
    assert.equal(page.nodes['frame-divider'].hidden, title === null);
  }
  page.unload.forEach(callback => callback());
  assert.equal(page.timers[0], null);
});

// @spec CLIENT-063 CLIENT-064 CLIENT-065
it('shows the host-resolved name and sends Back to the host history action', async () => {
  const page = await framePage();
  assert.equal(page.nodes['site-name'].textContent, '<Remote site>');
  assert.equal(shownTitle(page), '<b>Library</b>');
  await page.nodes['frame-back'].click();
  assert.deepEqual(page.calls.map(call => call.command), [
    'embedded_frame_info', 'get_embedded_tabs', 'resize_embedded_site', 'embedded_site_back',
  ]);
  assert.ok(page.calls.every(call => call.command === 'resize_embedded_site' || call.args === undefined));
});

// @spec CLIENT-122
it('sends Home and Close to their host actions', async () => {
  const page = await framePage();
  await page.nodes['frame-home'].click();
  await page.nodes['frame-close'].click();
  assert.deepEqual(page.calls.filter(call => call.command !== 'resize_embedded_site').slice(-2).map(call => call.command), [
    'embedded_site_home', 'close_embedded_site',
  ]);
});

// @spec CLIENT-123
it('reloads the current embedded page through a URL-free host action', async () => {
  const page = await framePage();
  await page.nodes['frame-refresh'].click();
  assert.equal(page.calls.at(-1)!.command, 'embedded_site_refresh');
  assert.equal(page.calls.at(-1)!.args, undefined);
  const html = await readFile(new URL('../embedded-frame.html', import.meta.url), 'utf8');
  assert.match(html, /id="frame-home"[\s\S]*?<button id="frame-refresh"[^>]*aria-label="Refresh"[\s\S]*?id="frame-close"/);
});

// @spec CLIENT-123 CLIENT-066
it('reports reload failures and re-enables Refresh for retry', async () => {
  const page = await framePage({ failure: 'embedded_site_refresh' });
  await page.nodes['frame-refresh'].click();
  assert.match(page.nodes['frame-error'].textContent, /Navigation unavailable/);
  assert.equal(page.nodes['frame-error'].hidden, false);
  assert.equal(page.nodes['frame-refresh'].disabled, false);
});

// @spec CLIENT-063 CLIENT-127
it('reapplies the measured viewer bounds after Home recreates the remote webview', async () => {
  const page = await framePage();
  page.nodes['frame-header'].getBoundingClientRect = () => ({ bottom: 240 });
  await page.nodes['frame-home'].click();
  assert.equal(page.calls.filter(call => call.command === 'resize_embedded_site').at(-1)!.args.top, 240);
});

// @spec CLIENT-087 CLIENT-088 CLIENT-097
it('shows pushed page titles as plain text and hides the divider without a title', async () => {
  const page = await framePage();
  page.events[0]({ payload: 'Sign in' });
  assert.equal(shownTitle(page), 'Sign in');
  assert.equal(page.nodes['frame-divider'].hidden, false);
  assert.equal(page.nodes['page-title'].children.length, 0);
  assert.equal(page.nodes['page-title'].listeners.click, undefined);
  page.events[0]({ payload: null });
  assert.equal(shownTitle(page), null);
  assert.equal(page.nodes['page-title'].textContent, '');
  assert.equal(page.nodes['frame-divider'].hidden, true);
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
it('renders a compact header with a borderless icon-only Back, the site name, and the page title', async () => {
  const html = await readFile(new URL('../embedded-frame.html', import.meta.url), 'utf8');
  const css = await readFile(new URL('../src/embedded-frame.css', import.meta.url), 'utf8');
  assert.match(html, /<button id="frame-back"[^>]*aria-label="Back"/);
  assert.match(html, /<button id="frame-home"[^>]*aria-label="Home"/);
  assert.match(html, /<button id="frame-close"[^>]*aria-label="Close"/);
  assert.match(html, /id="frame-actions"/);
  assert.doesNotMatch(html, /<button id="frame-back"[^>]*>\s*Back\s*</);
  assert.match(html, /id="frame-divider"[^>]*aria-hidden="true"[^>]*>·</);
  assert.doesNotMatch(html, /breadcrumbs/);
  const rule = (selector: string) => css.match(new RegExp(`${selector}\\s*\\{([^}]*)\\}`))![1];
  assert.match(rule('#frame-back, #frame-actions button'), /border:\s*1px solid transparent/);
  assert.match(rule('#frame-back, #frame-actions button'), /background:\s*transparent/);
  assert.match(rule('#frame-actions'), /justify-self:\s*end/);
  assert.match(rule('#frame-location'), /display:\s*flex/);
  assert.match(rule('#site-name'), /flex:\s*0 0 auto/);
  assert.match(rule('#site-name'), /max-width:\s*100%/);
  assert.match(rule('#page-title'), /flex:\s*1 1 0/);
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
  page.setInfo({ siteName: '<Remote site>', pageTitle: null, loading: true, loaded: true });
  await page.timers[0]();
  assert.equal(page.nodes['frame-progress'].hidden, false);
});
