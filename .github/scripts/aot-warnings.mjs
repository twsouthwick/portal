#!/usr/bin/env node
// @spec DELIVERY-033
// Gates Native AOT publish output: every IL trim/AOT warning must appear in the reviewed allowlist.
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const WARNING = /\bwarning (IL\d{4}): (.*?)(?: \[[^\]]*\])?\s*$/;

export function parseWarnings(text) {
  const found = new Set();
  for (const line of text.split(/\r?\n/)) {
    const match = WARNING.exec(line);
    if (match) found.add(`${match[1]}: ${match[2].trim()}`);
  }
  return [...found].sort();
}

export function parseAllowlist(text) {
  return text
    .split(/\r?\n/)
    .map(line => line.trim())
    .filter(line => line && !line.startsWith('#'));
}

export function compareWarnings(found, allowed) {
  const allowedSet = new Set(allowed);
  const foundSet = new Set(found);
  return {
    unexpected: found.filter(warning => !allowedSet.has(warning)),
    stale: allowed.filter(warning => !foundSet.has(warning)),
  };
}

async function main([logPath, allowlistPath]) {
  if (!logPath || !allowlistPath) {
    console.error('Usage: node .github/scripts/aot-warnings.mjs <publish-log> <allowlist>');
    return 2;
  }

  const found = parseWarnings(await readFile(logPath, 'utf8'));
  const { unexpected, stale } = compareWarnings(found, parseAllowlist(await readFile(allowlistPath, 'utf8')));
  for (const warning of stale) {
    console.log(`::warning title=Stale AOT warning allowlist entry::${warning}`);
  }
  if (unexpected.length > 0) {
    console.error(`Native AOT publish produced ${unexpected.length} warning(s) outside ${allowlistPath}:`);
    for (const warning of unexpected) console.error(`::error title=Unreviewed AOT warning::${warning}`);
    return 1;
  }

  console.log(`Native AOT publish produced ${found.length} reviewed warning(s).`);
  return 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  process.exitCode = await main(process.argv.slice(2));
}
