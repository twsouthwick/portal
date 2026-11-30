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
