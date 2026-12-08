import { readFile } from 'node:fs/promises';
import { stripTypeScriptTypes } from 'node:module';

/** Reads a frontend TypeScript source as JavaScript so tests can run it in a VM context. */
export async function readScript(relativePath: string): Promise<string> {
  return stripTypeScriptTypes(await readFile(new URL(relativePath, import.meta.url), 'utf8'));
}

export async function readScriptBundle(...relativePaths: string[]): Promise<string> {
  const sources = await Promise.all(relativePaths.map(relativePath => readScript(relativePath)));
  return sources.map(source => source
    .replace(/^import .*;\r?\n/gm, '')
    .replace(/^export (?=(?:function|const)\b)/gm, ''))
    .join('\n');
}
