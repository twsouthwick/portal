import assert from 'node:assert/strict';
import { mkdir, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { after, before, describe, it } from 'node:test';
import { verifyHeaderLayout } from './header-layout.ts';
import type { ClientAdapter } from './adapters/types.ts';

const clientDir = fileURLToPath(new URL('../', import.meta.url));
const artifactsDir = path.resolve(
  clientDir,
  process.env.DIGITAL_FORTRESS_CLIENT_ARTIFACTS ?? 'artifacts',
);
const adapterModule = await import(new URL(
  process.env.DIGITAL_FORTRESS_CLIENT_TEST_ADAPTER ?? './adapters/linux-tauri.ts',
  import.meta.url,
).href);
const adapter: ClientAdapter = await adapterModule.createAdapter();
let startupError: unknown;
let screenshotAttempted = false;
let screenshotError: unknown;
let diagnosticsWritten = false;
let cleanupAttempted = false;

async function writeDiagnostics(error: any) {
  const diagnostics = await adapter.diagnostics();
  await writeFile(
    path.join(artifactsDir, 'diagnostics.log'),
    [error?.stack ?? error?.message ?? error, diagnostics].filter(Boolean).join('\n\n'),
  );
}

// @spec CLIENT-001 CLIENT-003
describe('Digital Fortress native client', { timeout: 180000 }, () => {
  before(async () => {
    await mkdir(artifactsDir, { recursive: true });
    try {
      await adapter.launch();
    } catch (error) {
      startupError = error;
      await writeDiagnostics(error);
      throw error;
    }
  });

  after(async () => {
    if (!screenshotAttempted) {
      try {
        await adapter.captureScreenshot(path.join(artifactsDir, 'digital-fortress-client.png'));
      } catch (error) {
        screenshotError = error;
      }
    }
    if (!diagnosticsWritten) {
      try {
        await writeDiagnostics([screenshotError, startupError].filter(Boolean).join('\n\n'));
      } catch {
        // A setup failure already fails the suite; the upload step reports missing evidence.
      }
    }
    if (!cleanupAttempted) {
      try {
        await adapter.cleanup();
      } catch {
        // A setup failure already fails the suite; still finish teardown best-effort.
      }
    }
  });

  it('shows the visible onboarding heading', async () => {
    assert.equal(await adapter.isVisible({ role: 'heading', text: 'Add your Digital Fortress' }), true);
  });

  // @spec CLIENT-071 CLIENT-073
  it('offers Connect and explains browser sign-in', async () => {
    assert.equal(await adapter.isVisible({ text: 'Connect to open sign-in in your browser.' }), true);
    assert.equal(await adapter.isVisible({ text: 'Connect' }), true);
  });

  // @spec CLIENT-077 CLIENT-085 CLIENT-086
  it('keeps the catalog header and Settings usable at narrow widths', async () => {
    assert.equal(await adapter.evaluate(`(${verifyHeaderLayout})()`), true);
  });

  // @spec CLIENT-060 CLIENT-062
  it('evaluates and validates home-network ranges in the native host', {
    skip: typeof adapter.homeNetworkStatus !== 'function',
  }, async () => {
    assert.equal(await adapter.homeNetworkStatus!(['0.0.0.0/0', '::/0']), true);
    if (process.platform === 'linux') {
      assert.equal(await adapter.homeNetworkStatus!(['127.0.0.1/32']), true);
    }
    await assert.rejects(
      adapter.homeNetworkStatus!(['1:2:3:4:5:6:7::8/64']),
      /Invalid homeNetworkCidrs/,
    );
  });

  it('captures a screenshot of the running client', async () => {
    screenshotAttempted = true;
    try {
      await adapter.captureScreenshot(path.join(artifactsDir, 'digital-fortress-client.png'));
    } catch (error) {
      screenshotError = error;
      throw error;
    }
  });

  it('writes driver diagnostics', async () => {
    await writeDiagnostics(screenshotError);
    diagnosticsWritten = true;
  });

  it('cleans up the client driver', async () => {
    cleanupAttempted = true;
    await adapter.cleanup();
  });
});
