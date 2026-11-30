import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { it } from 'node:test';
import { runInNewContext } from 'node:vm';

async function framePage({ failure = null } = {}) {
  const calls = [];
  const nodes = Object.fromEntries(['site-name', 'frame-back', 'frame-close', 'frame-error', 'frame-header']
    .map(id => [id, {
      textContent: '', hidden: true, disabled: false, listeners: {},
      addEventListener(event, handler) { this.listeners[event] = handler; },
      getBoundingClientRect() { return { bottom: 80 }; },
      async click() { await this.listeners.click(); },
    }]));
  const observers = [];
  const source = await readFile(new URL('../src/embedded-frame.js', import.meta.url), 'utf8');
  runInNewContext(source, {
    document: { getElementById: id => nodes[id], documentElement: {} },
    window: {
      __TAURI__: { core: { invoke: async (command, args) => {
        calls.push({ command, args });
        if (command === failure) throw new Error('Navigation unavailable');
        if (command === 'embedded_frame_info') return { siteName: '<Remote site>' };
      } } },
    },
    ResizeObserver: class {
      constructor(callback) { observers.push(callback); }
      observe() {}
    },
  });
  await new Promise(resolve => setTimeout(resolve));
  return { calls, nodes, observers };
}

// @spec CLIENT-063 CLIENT-064 CLIENT-065
it('shows the host-resolved name and sends Back and Return to Digital Fortress to distinct host actions', async () => {
  const page = await framePage();
  assert.equal(page.nodes['site-name'].textContent, '<Remote site>');
  await page.nodes['frame-back'].click();
  await page.nodes['frame-close'].click();
  assert.deepEqual(page.calls.map(call => call.command), [
    'embedded_frame_info', 'resize_embedded_site', 'embedded_site_back', 'close_embedded_site',
  ]);
  assert.ok(page.calls.every(call => call.command === 'resize_embedded_site' || call.args === undefined));
});

// @spec CLIENT-063
it('reserves the measured header height again when the frame is resized', async () => {
  const page = await framePage();
  await page.observers[0]();
  const resize = page.calls.filter(call => call.command === 'resize_embedded_site');
  assert.equal(resize.length, 2);
  assert.equal(resize[1].args.top, 80);
});

// @spec CLIENT-066
it('reports navigation errors and re-enables both controls for retry', async () => {
  const page = await framePage({ failure: 'embedded_site_back' });
  await page.nodes['frame-back'].click();
  assert.match(page.nodes['frame-error'].textContent, /Navigation unavailable/);
  assert.equal(page.nodes['frame-error'].hidden, false);
  assert.equal(page.nodes['frame-back'].disabled, false);
  assert.equal(page.nodes['frame-close'].disabled, false);
  await page.nodes['frame-close'].click();
  assert.equal(page.calls.at(-1).command, 'close_embedded_site');
});
