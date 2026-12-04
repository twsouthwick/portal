import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { it } from 'node:test';
import { runInNewContext } from 'node:vm';

async function framePage({ failure = null } = {}) {
  const calls = [];
  const nodes = Object.fromEntries(['site-name', 'breadcrumbs', 'frame-back', 'frame-error', 'frame-header']
    .map(id => [id, {
      textContent: '', hidden: true, disabled: false, listeners: {}, children: [],
      addEventListener(event, handler) { this.listeners[event] = handler; },
      getBoundingClientRect() { return { bottom: 80 }; },
      async click() { await this.listeners.click(); },
      replaceChildren(...children) { this.children = children; },
    }]));
  const observers = [];
  const events = [];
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
          if (command === 'embedded_frame_info') return {
            siteName: '<Remote site>',
            breadcrumbs: ['alpha', 'beta', '…', 'omega'],
          };
        } },
        event: { listen: async (name, callback) => {
          assert.equal(name, 'embedded-breadcrumbs');
          events.push(callback);
        } },
      },
      addEventListener() {},
    },
    ResizeObserver: class {
      constructor(callback) { observers.push(callback); }
      observe() {}
    },
  });
  await new Promise(resolve => setTimeout(resolve));
  return { calls, nodes, observers, events };
}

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
