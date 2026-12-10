import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { windowsMsiConfig } from './release-policy.mjs';

const workflow = await readFile(new URL('../workflows/native-release.yaml', import.meta.url), 'utf8');
const tauriConfig = JSON.parse(await readFile(new URL('../../DigitalFortress.Client/src-tauri/tauri.conf.json', import.meta.url), 'utf8'));
const clientCargo = await readFile(new URL('../../DigitalFortress.Client/src-tauri/Cargo.toml', import.meta.url), 'utf8');
const clientLib = await readFile(new URL('../../DigitalFortress.Client/src-tauri/src/lib.rs', import.meta.url), 'utf8');

// @spec DELIVERY-012 CLIENT-006
test('Android release builds one signed APK for arm64-v8a and x86_64', () => {
  assert.match(workflow, /android build --ci --apk --target aarch64 --target x86_64/);
  assert.match(workflow, /ANDROID_KEYSTORE_BASE64/);
  assert.match(workflow, /ANDROID_KEYSTORE_PASSWORD/);
  assert.match(workflow, /ANDROID_KEY_ALIAS/);
  assert.match(workflow, /apksigner.*verify/);
  assert.match(workflow, /arm64-v8a/);
  assert.match(workflow, /native_code[\s\S]*arm64-v8a[\s\S]*x86_64/);
  assert.match(workflow, /configure-android-signing\.mjs/);
  assert.match(workflow, /escapeJavaPropertiesValue/);
  assert.doesNotMatch(workflow, /printf 'keyAlias=/);
  assert.doesNotMatch(workflow, /smoke\.keystore/);
});

// @spec CLIENT-007
test('native artifacts receive MinVer display versions and monotonic Android version codes', () => {
  assert.match(workflow, /MinVerVersion/);
  assert.match(workflow, /versionCode/);
  assert.match(workflow, /GITHUB_RUN_NUMBER/);
  assert.match(workflow, /version=%s/);
});

// @spec DELIVERY-039 CLIENT-007
test('Windows MSI uses a numeric WiX version without changing the app MinVer', () => {
  for (const [version, wixVersion] of [
    ['0.0.0-alpha.0.237', '0.0.0'],
    ['1.2.3-alpha.0.65536', '1.2.3'],
    ['1.2.3', '1.2.3'],
  ]) {
    assert.deepEqual(windowsMsiConfig(version), {
      version,
      bundle: { windows: { wix: { version: wixVersion } } },
    });
  }
  assert.throws(() => windowsMsiConfig('1.2.65536-alpha.0.1'), /WiX/);
  assert.match(workflow, /windowsMsiConfig\(process\.env\.VERSION\)/);
});

// @spec DELIVERY-039 DELIVERY-040
test('native release builds, installs, and launches matching-architecture desktop packages', () => {
  assert.ok(/runner: windows-2022\s+arch: x86_64/.test(workflow), 'Windows x64 uses a native runner');
  assert.ok(/runner: windows-11-arm\s+arch: arm64/.test(workflow), 'Windows ARM64 uses a native runner');
  assert.ok(/--bundles msi/.test(workflow), 'Windows builds an MSI bundle');
  assert.ok(!/--no-bundle/.test(workflow), 'Windows does not publish a raw executable');
  assert.ok(/bundle\/msi\/\*\.msi/.test(workflow), 'the MSI bundle is selected as the release artifact');
  assert.ok(/msiexec\.exe/.test(workflow), 'the MSI is installed before upload');
  assert.ok(workflow.includes('digital-fortress://'));
  assert.ok(/x86_64-pc-windows-msvc[\s\S]*--target \$\{\{ matrix\.rust \}\}/.test(workflow), 'the MSI target matches its runner');
  assert.ok(/x86_64[\s\S]*arm64/.test(workflow), 'both Windows architectures are built');
  assert.ok(/Build release AppImage[\s\S]*--bundles appimage/.test(workflow), 'Linux retains AppImage builds');
  assert.match(workflow, /gio mime x-scheme-handler\/digital-fortress/, 'Linux verifies the registered default handler');
  assert.match(workflow, /Exec=.*\$image.*%u/, 'the handler must launch the AppImage under test');
  assert.deepEqual(tauriConfig.bundle.windows?.webviewInstallMode, { type: 'downloadBootstrapper' });
});

// @spec CLIENT-151
test('desktop client registers its URL scheme but only handles OIDC callbacks on Android', () => {
  assert.deepEqual(tauriConfig.plugins['deep-link'].desktop?.schemes, ['digital-fortress']);
  assert.match(clientCargo, /\[target\.'cfg\(any\(target_os = "linux", target_os = "windows", target_os = "android"\)\)'\.dependencies\]/);
  assert.match(clientLib, /plugin\(tauri_plugin_deep_link::init\(\)\)/);
  assert.match(clientLib, /#\[cfg\(target_os = "linux"\)\]\s*if app\.env\(\)\.appimage\.is_some\(\) \{[^}]*register_all\(\)\?/);
  assert.match(clientLib, /#\[cfg\(target_os = "android"\)\][\s\S]*on_open_url/);
});
