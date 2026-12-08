import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { it } from 'node:test';

const mainStyle = new URL('../src/style.css', import.meta.url);
const frameStyle = new URL('../src/embedded-frame.css', import.meta.url);

async function themeStyles() {
  const main = await readFile(mainStyle, 'utf8');
  const shared = main.match(/@import\s+["']([^"']*theme\.css)["'];/);
  return { main, theme: shared ? await readFile(new URL(shared[1], mainStyle), 'utf8') : main };
}

function variables(block: string): Record<string, string> {
  return Object.fromEntries([...block.matchAll(/(--[\w-]+)\s*:\s*(#[\da-f]{6})\s*;/gi)]
    .map(([, name, value]) => [name, value]));
}

function themes(css: string) {
  const dark = css.match(/:root\s*\{([^}]*)\}/);
  const light = css.match(/@media\s*\(prefers-color-scheme:\s*light\)\s*\{\s*:root\s*\{([^}]*)\}/);
  assert.ok(dark && light, 'both system color schemes must define theme tokens');
  return { dark: variables(dark[1]), light: variables(light[1]) };
}

function rgb(hex: string | undefined): number[] {
  assert.match(hex ?? '', /^#[\da-f]{6}$/i, `expected a hex color, got ${hex}`);
  return [1, 3, 5].map(offset => parseInt(hex!.slice(offset, offset + 2), 16));
}

function luminance(color: number[]) {
  return color.map(value => value / 255)
    .map(value => value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4)
    .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0);
}

function contrast(first: number[], second: number[]) {
  const [low, high] = [luminance(first), luminance(second)].sort((a, b) => a - b);
  return (high + 0.05) / (low + 0.05);
}

// @spec CLIENT-055
it('uses neutral system surfaces, a blue accent, and readable theme colors', async () => {
  const { main, theme } = await themeStyles();
  const schemes = themes(theme);
  const backHover = main.match(/\.back-button:hover\s*\{[^}]*background:\s*var\((--[\w-]+)\)/)?.[1];
  assert.ok(backHover, 'back-button hover should use a theme color');
  assert.ok(luminance(rgb(schemes.dark['--bg'])) < luminance(rgb(schemes.light['--bg'])));

  for (const [name, colors] of Object.entries(schemes)) {
    for (const token of ['--bg', '--surface', '--surface-2']) {
      const [red, green, blue] = rgb(colors[token]);
      assert.equal(red, green, `${name} ${token} should be neutral`);
      assert.equal(green, blue, `${name} ${token} should be neutral`);
    }
    const [red, green, blue] = rgb(colors['--accent']);
    assert.ok(blue > green && green > red, `${name} primary accent should be blue`);

    const textPairs = [
      ['--text', '--bg'], ['--text', '--surface'], ['--text', '--surface-2'],
      ['--muted', '--bg'], ['--muted', '--surface'], ['--muted', '--surface-2'],
      ['--accent-text', '--bg'], ['--accent-text', '--surface'], ['--accent-text', '--surface-2'],
      ['--accent-text', backHover],
      ['--accent-text', '--info-bg'], ['--accent-text', '--warn-bg'], ['--accent-text', '--error-bg'],
      ['--accent-ink', '--accent'], ['--accent-ink', '--accent-hover'],
      ['--ok', '--ok-bg'], ['--warn', '--warn-bg'], ['--error', '--error-bg'],
      ['--error', '--bg'], ['--info', '--info-bg'],
    ];
    const boundaryPairs = [
      ['--border-strong', '--bg'], ['--border-strong', '--surface'], ['--border-strong', '--surface-2'],
      ['--focus', '--bg'], ['--focus', '--surface'], ['--focus', '--surface-2'],
      ['--accent-border', '--bg'], ['--accent-border', '--surface'],
    ];
    for (const [minimum, pairs] of [[4.5, textPairs], [3, boundaryPairs]] as [number, string[][]][]) {
      for (const [foreground, background] of pairs) {
        const ratio = contrast(rgb(colors[foreground]), rgb(colors[background]));
        assert.ok(ratio >= minimum, `${name} ${foreground} on ${background}: ${ratio.toFixed(2)} < ${minimum}`);
      }
    }
  }
});

// @spec CLIENT-055 CLIENT-077
it('keeps the offline filter switch visible in both themes', async () => {
  const { main, theme } = await themeStyles();
  const unchecked = main.match(/\.offline-filter input\s*\{([^}]*)\}/)?.[1];
  const checked = main.match(/\.offline-filter input:checked\s*\{([^}]*)\}/)?.[1];
  assert.ok(unchecked && checked, 'the offline filter must define both switch states');
  const uncheckedBorder = unchecked.match(/border:\s*[^;]*var\((--[\w-]+)\)/)?.[1];
  const checkedBorder = checked.match(/border-color:\s*var\((--[\w-]+)\)/)?.[1];
  assert.ok(uncheckedBorder && checkedBorder, 'both states must use theme colors for the boundary');

  for (const [name, colors] of Object.entries(themes(theme))) {
    for (const token of [uncheckedBorder, checkedBorder]) {
      const ratio = contrast(rgb(colors[token]), rgb(colors['--surface']));
      assert.ok(ratio >= 3, `${name} ${token} switch boundary: ${ratio.toFixed(2)} < 3`);
    }
  }
});

// @spec CLIENT-055 CLIENT-056
it('keeps colored categories and their icons legible', async () => {
  const { main, theme } = await themeStyles();
  const tones = [...main.matchAll(/\[data-tone="\d+"\]\s*\{[^}]*--tone:\s*(#[\da-f]{6})/gi)]
    .map(([, color]) => rgb(color));
  assert.ok(tones.length > 1, 'category tiles should retain their distinct colors');
  for (const [name, colors] of Object.entries(themes(theme))) {
    const background = rgb(colors['--bg']);
    for (const tone of tones) {
      const darkestPreview = tone.map(channel => Math.round(channel * 0.84));
      const ratio = contrast(rgb(colors['--tile-ink']), darkestPreview);
      assert.ok(ratio >= 4.5, `${name} category icon contrast: ${ratio.toFixed(2)} < 4.5`);

      const card = tone.map((channel, index) => channel * 0.14 + background[index] * 0.86);
      for (const token of ['--text', '--muted']) {
        const textRatio = contrast(rgb(colors[token]), card);
        assert.ok(textRatio >= 4.5, `${name} ${token} on category: ${textRatio.toFixed(2)} < 4.5`);
      }
      for (const token of ['--border-strong', '--focus']) {
        const boundaryRatio = contrast(rgb(colors[token]), card);
        assert.ok(boundaryRatio >= 3, `${name} ${token} on category: ${boundaryRatio.toFixed(2)} < 3`);
      }
    }
  }
});

// @spec CLIENT-055 CLIENT-063
it('uses the same system theme for the app and the desktop embedded frame', async () => {
  const { main } = await themeStyles();
  const frame = await readFile(frameStyle, 'utf8');
  const shared = main.match(/@import\s+["']([^"']*theme\.css)["'];/);
  assert.ok(shared, 'the app should load a shared theme');
  const frameShared = frame.match(/@import\s+["']([^"']*theme\.css)["'];/);
  assert.equal(frameShared?.[1], shared[1], 'the embedded frame should load the same theme');
  assert.match(frame, /color:\s*var\(--text\)/);
  assert.match(frame, /background:\s*var\(--bg\)/);
  assert.match(frame, /outline:\s*[^;]*var\(--focus\)/);
});

// @spec CLIENT-138
it('gives private mode a distinct header color that keeps CLIENT-055 contrast', async () => {
  const { theme } = await themeStyles();
  for (const [name, colors] of Object.entries(themes(theme))) {
    for (const [foreground, background, minimum] of [
      ['--private-ink', '--private-bg', 4.5], ['--text', '--private-bg', 4.5], ['--muted', '--private-bg', 4.5],
      ['--private-ink', '--bg', 4.5],
      ['--private-border', '--bg', 3], ['--private-border', '--private-bg', 3],
    ] as [string, string, number][]) {
      const ratio = contrast(rgb(colors[foreground]), rgb(colors[background]));
      assert.ok(ratio >= minimum, `${name} ${foreground} on ${background}: ${ratio.toFixed(2)} < ${minimum}`);
    }
    const [red, green, blue] = rgb(colors['--private-border']);
    assert.ok(red > green && blue > green, `${name} private color should be purple, not the blue accent`);
  }
});
