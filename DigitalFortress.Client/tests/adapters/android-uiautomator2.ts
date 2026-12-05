import { execFile, spawn } from 'node:child_process';
import { writeFile } from 'node:fs/promises';
import net from 'node:net';
import { Builder, By, error } from 'selenium-webdriver';
import type { WebDriver } from 'selenium-webdriver';
import type { ChildProcessWithoutNullStreams } from 'node:child_process';
import { connectWebView, headingExpression } from './android-webview.ts';
import type { ClientAdapter, VisibilityQuery } from './types.ts';

const packageName = 'app.swick.digitalfortress.client';

async function unusedPort(): Promise<number> {
  const server = net.createServer();
  await new Promise<void>((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  const port = (server.address() as net.AddressInfo).port;
  await new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
  return port;
}

const deviceUnavailable = /\bdevice offline\b|\bdevice '[^']*' not found\b|\bno devices\/emulators found\b/i;

function adb(args: string[]): Promise<string> {
  return new Promise((resolve, reject) => {
    execFile('adb', args, { timeout: 10000 }, (failure, stdout) => failure ? reject(failure) : resolve(stdout.trim()));
  });
}

async function waitForDevice(timeout = 120000) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    const state = await adb(['get-state']).catch(() => '');
    if (state === 'device' && await adb(['shell', 'getprop', 'sys.boot_completed']).catch(() => '') === '1') return;
    if (state !== 'device') await adb(['reconnect', 'offline']).catch(() => {});
    await new Promise(resolve => setTimeout(resolve, 2000));
  }
  throw new Error('Timed out waiting for the Android device to become ready.');
}

// @spec DELIVERY-030
export async function createSession<T>(
  build: () => Promise<T>,
  waitUntilReady: () => Promise<unknown> = waitForDevice,
  record: (observation: string) => void = () => {},
): Promise<T> {
  try {
    return await build();
  } catch (failure: any) {
    if (!deviceUnavailable.test(String(failure?.message ?? failure))) throw failure;
    record(`Retrying Android session creation after adb reported the device unavailable: ${failure.message}`);
    await waitUntilReady();
    return build();
  }
}

export async function isVisible(
  driver: WebDriver,
  { role, text }: VisibilityQuery,
  record: (observation: string) => void = () => {},
): Promise<boolean> {
  if (role) throw new Error(`Unsupported native UI role: ${role}`);
  try {
    return await driver.wait(async () => {
      const webviews = await driver.findElements(By.className('android.webkit.WebView'));
      for (const webview of webviews) {
        const elements = await webview.findElements(By.xpath('.//*'));
        for (const element of elements) {
          const label = (await element.getText()).trim();
          const description = (await element.getDomAttribute('content-desc') ?? '').trim();
          if (label === text || description === text) {
            const displayed = await element.getDomAttribute('displayed');
            record(`Matched requested text ${JSON.stringify(text)}: displayed=${displayed}`);
            if (displayed === 'true') return true;
          }
        }
      }
      return false;
    }, 10000);
  } catch (failure) {
    if (failure instanceof error.TimeoutError) return false;
    throw failure;
  }
}

export async function createAdapter(): Promise<ClientAdapter> {
  let driver: WebDriver | undefined;
  let service: ChildProcessWithoutNullStreams | undefined;
  let serviceError: Error | undefined;
  let output = '';
  const observations = new Set<string>();
  let webview: Awaited<ReturnType<typeof connectWebView>> | undefined;

  return {
    async launch() {
      const port = await unusedPort();
      service = spawn('appium', ['--address', '127.0.0.1', '--port', String(port)]);
      service.stdout.on('data', data => { output += data; });
      service.stderr.on('data', data => { output += data; });
      service.on('error', error => { serviceError = error; });

      const deadline = Date.now() + 30000;
      while (true) {
        if (serviceError || service.exitCode !== null || service.signalCode !== null) {
          throw new Error(`Appium failed to start: ${serviceError ?? service.exitCode ?? service.signalCode}`);
        }
        try {
          const response = await fetch(`http://127.0.0.1:${port}/status`, { signal: AbortSignal.timeout(1000) });
          if (response.ok) break;
        } catch {
          // Wait for the driver to start listening.
        }
        if (Date.now() >= deadline) throw new Error('Timed out starting Appium.');
        await new Promise(resolve => setTimeout(resolve, 200));
      }

      driver = await createSession(() => new Builder()
        .usingServer(`http://127.0.0.1:${port}`)
        .withCapabilities({
          browserName: '',
          platformName: 'Android',
          'appium:automationName': 'UiAutomator2',
          'appium:deviceName': 'Android Emulator',
          'appium:appPackage': packageName,
          'appium:appActivity': '.MainActivity',
          'appium:noReset': true,
        })
        .build(), waitForDevice, observation => observations.add(observation));
    },

    async isVisible(query) {
      if (query.role === 'heading') {
        webview ??= await connectWebView(packageName);
        return driver!.wait(async () => {
          const visible = await webview!.evaluate(headingExpression(query.text));
          if (typeof visible !== 'boolean') throw new Error('WebView returned an invalid heading visibility result.');
          return visible;
        }, 10000)
          .catch(failure => {
            if (failure instanceof error.TimeoutError) return false;
            throw failure;
          });
      }
      return isVisible(driver!, query, observation => observations.add(observation));
    },

    async evaluate(expression) {
      webview ??= await connectWebView(packageName);
      return webview.evaluate(expression);
    },

    async captureScreenshot(file) {
      if (!driver) throw new Error('Cannot capture a screenshot: the Android driver did not start.');
      const screenshot = await driver.takeScreenshot();
      if (!screenshot) throw new Error('The WebDriver returned an empty screenshot.');
      await writeFile(file, screenshot, 'base64');
    },

    async diagnostics() {
      return [
        observations.size ? `UI observations:\n${[...observations].join('\n')}` : '',
        output ? `Appium output:\n${output}` : '',
      ].filter(Boolean).join('\n\n');
    },

    async cleanup() {
      try {
        try {
          if (webview) await webview.cleanup();
        } finally {
          if (driver) await driver.quit();
        }
      } finally {
        if (service && service.exitCode === null && service.signalCode === null && !serviceError) {
          const exited = new Promise(resolve => service!.once('exit', resolve));
          service.kill();
          await exited;
        }
      }
    },
  };
}
