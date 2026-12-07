import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { it } from 'node:test';

// @spec CLIENT-054
it('keeps the Android cookie-clear library namespace distinct from the app identifier', async () => {
  const [appConfig, pluginBuild] = await Promise.all([
    readFile(new URL('../src-tauri/tauri.conf.json', import.meta.url), 'utf8'),
    readFile(new URL('../src-tauri/embedded-cookie-clear/android/build.gradle.kts', import.meta.url), 'utf8'),
  ]);
  const appIdentifier = JSON.parse(appConfig).identifier;
  const pluginNamespace = pluginBuild.match(/^\s*namespace\s*=\s*"([^"]+)"/m)?.[1];

  assert.ok(pluginNamespace, 'Android plugin Gradle namespace must be configured');
  assert.notEqual(pluginNamespace, appIdentifier);
});

// @spec CLIENT-051 CLIENT-125 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-131 CLIENT-132 CLIENT-135
it('hosts Android browsing above the retained catalog without declaring another activity', async () => {
  const [manifest, host] = await Promise.all([
    readFile(new URL('../src-tauri/embedded-cookie-clear/android/src/main/AndroidManifest.xml', import.meta.url), 'utf8'),
    readFile(new URL('../src-tauri/src/embedded.rs', import.meta.url), 'utf8'),
  ]);
  assert.doesNotMatch(manifest, /<activity\b|android:taskAffinity/);
  for (const command of ['open_tab', 'select_tab', 'close_tab', 'show_catalog', 'tabs', 'reorder_tabs', 'close_site']) {
    assert.match(host, new RegExp(`tauri_plugin_embedded_cookie_clear::${command}\\b`));
  }
  assert.doesNotMatch(host, /async fn attach_android_frame/);
});
