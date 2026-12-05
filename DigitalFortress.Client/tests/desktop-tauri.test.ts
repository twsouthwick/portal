import assert from 'node:assert/strict';
import { it } from 'node:test';
import { isVisible } from './adapters/linux-tauri.ts';

interface FakeElement {
  tag: string;
  text: string;
  visible: boolean;
}

function driverFor(elements: FakeElement[]): any {
  return {
    async wait(condition: () => unknown) { return condition(); },
    async findElements(locator: { value: string }) {
      const selectors = locator.value.split(',').map(selector => selector.trim());
      return elements.filter(element => selectors.includes(`main ${element.tag}`)).map(element => ({
        async isDisplayed() { return element.visible; },
        async getText() { return element.text; },
      }));
    },
  };
}

// @spec CLIENT-001 CLIENT-003 CLIENT-073
it('finds visible onboarding buttons as well as paragraphs without matching hidden or incorrect text', async () => {
  const driver = driverFor([
    { tag: 'h1', text: 'Add your Digital Fortress', visible: true },
    { tag: 'p', text: 'Connect to open sign-in in your browser.', visible: true },
    { tag: 'button', text: 'Connect', visible: true },
    { tag: 'button', text: 'Hidden', visible: false },
    { tag: 'span', text: 'Other', visible: true },
  ]);
  assert.equal(await isVisible(driver, { role: 'heading', text: 'Add your Digital Fortress' }), true);
  assert.equal(await isVisible(driver, { text: 'Connect to open sign-in in your browser.' }), true);
  assert.equal(await isVisible(driver, { text: 'Connect' }), true);
  assert.equal(await isVisible(driver, { text: 'Hidden' }), false);
  assert.equal(await isVisible(driver, { text: 'Connect to' }), false);
  assert.equal(await isVisible(driver, { text: 'Other' }), false);
});
