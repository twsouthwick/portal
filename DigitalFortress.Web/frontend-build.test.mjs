import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';

const web = dirname(fileURLToPath(import.meta.url));
const root = resolve(web, '..');
const readJson = async path => JSON.parse(await readFile(resolve(root, path), 'utf8'));

// @spec DELIVERY-037 DELIVERY-038
test('both frontends use the same Vite and TypeScript versions', async () => {
  const [webPackage, clientPackage, webLock, clientLock, webConfig, clientConfig] = await Promise.all([
    readJson('DigitalFortress.Web/package.json'),
    readJson('DigitalFortress.Client/package.json'),
    readJson('DigitalFortress.Web/package-lock.json'),
    readJson('DigitalFortress.Client/package-lock.json'),
    readJson('DigitalFortress.Web/tsconfig.json'),
    readJson('DigitalFortress.Client/tsconfig.json'),
  ]);
  for (const dependency of ['vite', 'typescript', '@types/node']) {
    assert.ok(webPackage.devDependencies[dependency], `Web uses ${dependency}`);
    assert.equal(webPackage.devDependencies[dependency], clientPackage.devDependencies[dependency], dependency);
    assert.equal(webLock.packages[`node_modules/${dependency}`].version,
      clientLock.packages[`node_modules/${dependency}`].version, `${dependency} lockfile version`);
  }
  assert.equal(webPackage.devDependencies.webpack, undefined);
  for (const option of [
    'strict', 'noEmit', 'allowImportingTsExtensions', 'erasableSyntaxOnly',
    'verbatimModuleSyntax', 'isolatedModules', 'moduleDetection',
    'noUncheckedSideEffectImports', 'skipLibCheck',
  ]) {
    assert.equal(webConfig.compilerOptions[option], clientConfig.compilerOptions[option], option);
  }
  assert.equal(webConfig.compilerOptions.strict, true);
});

// @spec DELIVERY-001 DELIVERY-037
test('Web development and production bundles preserve the browser asset contract', { timeout: 120_000 }, async () => {
  for (const [command, development] of [['dev', true], ['build', false]]) {
    // npm is a .cmd launcher on Windows, which requires a shell.
    execFileSync('npm', ['run', command], { cwd: web, stdio: 'pipe', shell: process.platform === 'win32' });
    const dist = resolve(web, 'wwwroot/dist');
    const [js, css] = await Promise.all([
      readFile(resolve(dist, 'app.js'), 'utf8'),
      readFile(resolve(dist, 'app.css'), 'utf8'),
    ]);

    const fonts = [...css.matchAll(/url\(["']?([^"')]+\.woff2?(?:\?[^"')]*)?)["']?\)/g)];
    assert.ok(fonts.length > 0, `${command}: CSS references emitted fonts`);
    for (const [, url] of fonts) {
      assert.ok(!url.startsWith('/') && !url.startsWith('data:'), `${command}: relative font URL`);
      assert.ok((await readFile(resolve(dist, url.split('?')[0]))).length > 0, `${command}: ${url}`);
    }

    if (development) {
      assert.match(js, /sourceMappingURL=app\.js\.map/);
      assert.ok((await readFile(resolve(dist, 'app.js.map'))).length > 0);
    } else {
      assert.doesNotMatch(js, /\bconsole\.(?:log|warn|error|info|debug)\s*\(/);
    }

    let observed = false;
    globalThis.document = { readyState: 'complete', body: {}, querySelector: () => null };
    globalThis.HTMLElement = class HTMLElement {};
    globalThis.MutationObserver = class MutationObserver {
      observe() { observed = true; }
    };
    const module = await import(`data:text/javascript;base64,${Buffer.from(js).toString('base64')}`);
    for (const name of [
      'openUrlInNewTab', 'launchAppUrl', 'getBrowserInfo',
      'getItem', 'setItem', 'removeItem', 'clear', 'getKeys', 'hasKey',
      'abandonForeignPreferenceMigration', 'claimPreferenceMigration', 'completePreferenceMigration',
    ]) {
      assert.equal(typeof module[name], 'function', `${command}: export ${name}`);
    }
    assert.ok(observed, `${command}: reconnect observer is initialized`);
  }
});
