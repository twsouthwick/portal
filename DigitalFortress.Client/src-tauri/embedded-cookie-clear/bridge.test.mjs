import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

// @spec CLIENT-125 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-133
test('Android bridge exposes identity-qualified controls and metadata-only snapshots', () => {
  const rust = readFileSync(new URL('./src/lib.rs', import.meta.url), 'utf8');
  const kotlin = readFileSync(new URL('./android/src/main/java/app/swick/digitalfortress/client/EmbeddedCookieClearPlugin.kt', import.meta.url), 'utf8');
  for (const [api, command] of [
    ['open_tab', 'openTab'], ['select_tab', 'selectTab'], ['close_tab', 'closeTab'],
    ['close_all_tabs', 'closeAllTabs'], ['show_catalog', 'showCatalog'], ['tabs', 'tabs'],
    ['reorder_tabs', 'reorderTabs'],
  ]) {
    assert.match(rust, new RegExp(`pub async fn ${api}\\b`), api);
    assert.ok(rust.includes(`"${command}"`), command);
    assert.match(kotlin, new RegExp(`@Command\\s+fun ${command}\\(`), command);
  }
  const info = rust.match(/pub struct TabInfo\s*\{([^}]+)\}/s)?.[1];
  const snapshot = rust.match(/pub struct TabSnapshot\s*\{([^}]+)\}/s)?.[1];
  assert.ok(info);
  assert.ok(snapshot);
  assert.deepEqual([...info.matchAll(/pub (\w+):/g)].map(m => m[1]), ['id', 'site_name']);
  assert.deepEqual([...snapshot.matchAll(/pub (\w+):/g)].map(m => m[1]), ['tabs', 'selected_id', 'close_all_revision', 'viewer_visible']);
});

// @spec CLIENT-129 CLIENT-130 CLIENT-132
test('Close all revision is backward-compatible metadata shared with Android', () => {
  const rust = readFileSync(new URL('./src/lib.rs', import.meta.url), 'utf8');
  const kotlin = readFileSync(new URL('./android/src/main/java/app/swick/digitalfortress/client/EmbeddedCookieClearPlugin.kt', import.meta.url), 'utf8');
  assert.match(rust, /#\[serde\(default\)\]\s+pub close_all_revision: u64/);
  assert.match(kotlin, /result\.put\("closeAllRevision", snapshot\.closeAllRevision\)/);
});

// @spec CLIENT-127 CLIENT-131
test('Viewer foreground state is backward-compatible native lifecycle metadata', () => {
  const rust = readFileSync(new URL('./src/lib.rs', import.meta.url), 'utf8');
  const kotlin = readFileSync(new URL('./android/src/main/java/app/swick/digitalfortress/client/EmbeddedCookieClearPlugin.kt', import.meta.url), 'utf8');
  assert.match(rust, /#\[serde\(default\)\]\s+pub viewer_visible: bool/);
  assert.match(kotlin, /result\.put\("viewerVisible", snapshot\.viewerVisible\)/);
});
