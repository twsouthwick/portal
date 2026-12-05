import assert from 'node:assert/strict';
import { it } from 'node:test';
import { createSession, isVisible } from './adapters/android-uiautomator2.ts';

function driverFor(attributes: Record<string, string>, text = ''): any {
  const element = {
    async getText() { return text; },
    async getDomAttribute(name: string) { return attributes[name] ?? null; },
    async isDisplayed() { throw new Error('Native visibility must not execute JavaScript'); },
  };
  return {
    async wait(condition: () => unknown) { return condition(); },
    async findElements() {
      return [{ async findElements() { return [element]; } }];
    },
  };
}

it('checks native visibility for matching WebView content', async () => {
  const query = { text: 'Digital Fortress' };
  assert.equal(await isVisible(driverFor({ displayed: 'true' }, 'Digital Fortress'), query), true);
  assert.equal(await isVisible(driverFor({ displayed: 'false' }, 'Digital Fortress'), query), false);
  assert.equal(await isVisible(driverFor({ displayed: 'true' }, 'Other'), query), false);
  assert.equal(await isVisible(driverFor({ displayed: 'true', 'content-desc': 'Native client shell' }), { text: 'Native client shell' }), true);
  await assert.rejects(isVisible(driverFor({ displayed: 'true' }, 'Digital Fortress'), { ...query, role: 'heading' }), /Unsupported native UI role/);
});

it('records matching native visibility when an assertion fails', async () => {
  const observations: string[] = [];
  assert.equal(await isVisible(
    driverFor({ displayed: 'false' }, 'Digital Fortress'),
    { text: 'Digital Fortress' },
    observation => observations.push(observation),
  ), false);
  assert.deepEqual(observations, ['Matched requested text "Digital Fortress": displayed=false']);
});

// @spec DELIVERY-030
it('retries session creation once after adb reports the device unavailable', async () => {
  for (const message of ["Error executing adbExec. Original error: 'adb: device offline'", "error: device 'emulator-5554' not found"]) {
    const events: string[] = [];
    let attempts = 0;
    const session = await createSession(async () => {
      if (++attempts === 1) throw new Error(message);
      return 'driver';
    }, async () => events.push('wait'), observation => events.push(observation));
    assert.equal(session, 'driver');
    assert.equal(attempts, 2);
    assert.equal(events[1], 'wait');
    assert.match(events[0], /Retrying Android session creation/);
  }
});

// @spec DELIVERY-030
it('does not retry other or repeated session failures', async () => {
  let attempts = 0;
  let waits = 0;
  await assert.rejects(createSession(async () => { attempts++; throw new Error('An unknown server-side error occurred'); }, async () => { waits++; }), /unknown server-side/);
  assert.equal(attempts, 1);
  assert.equal(waits, 0);
  attempts = 0;
  await assert.rejects(createSession(async () => { attempts++; throw new Error('adb: device offline'); }, async () => { waits++; }), /device offline/);
  assert.equal(attempts, 2);
  assert.equal(waits, 1);
});
