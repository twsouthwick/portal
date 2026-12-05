import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { compareWarnings, parseAllowlist, parseWarnings } from './aot-warnings.mjs';

const log = [
  "/home/runner/work/portal/portal/DigitalFortress.Web/Program.cs(24,1): warning IL2026: Using member 'A.B()' which has 'RequiresUnreferencedCodeAttribute'. [/home/runner/work/portal/portal/DigitalFortress.Web/DigitalFortress.Web.csproj]",
  "C:\\src\\DigitalFortress.Web\\Program.cs(30,5): warning IL2026: Using member 'A.B()' which has 'RequiresUnreferencedCodeAttribute'. [C:\\src\\DigitalFortress.Web\\DigitalFortress.Web.csproj]",
  "ILC : Trim analysis warning IL2104: Assembly 'YamlDotNet' produced trim warnings. For more information see https://aka.ms/il2104 [/x/DigitalFortress.Web.csproj]",
  "/x/Foo.cs(1,1): warning CS0618: 'Old' is obsolete [/x/a.csproj]",
  'Build succeeded.',
].join('\n');

// @spec DELIVERY-033
test('parses distinct IL warnings without paths, positions, or project suffixes', () => {
  assert.deepEqual(parseWarnings(log), [
    "IL2026: Using member 'A.B()' which has 'RequiresUnreferencedCodeAttribute'.",
    "IL2104: Assembly 'YamlDotNet' produced trim warnings. For more information see https://aka.ms/il2104",
  ]);
});

// @spec DELIVERY-033
test('reports warnings outside the allowlist and allowlist entries no longer produced', () => {
  const allowed = parseAllowlist([
    '# Reviewed trim gaps',
    '',
    "IL2104: Assembly 'YamlDotNet' produced trim warnings. For more information see https://aka.ms/il2104",
    "IL2104: Assembly 'Gone' produced trim warnings.",
  ].join('\n'));
  assert.deepEqual(compareWarnings(parseWarnings(log), allowed), {
    unexpected: ["IL2026: Using member 'A.B()' which has 'RequiresUnreferencedCodeAttribute'."],
    stale: ["IL2104: Assembly 'Gone' produced trim warnings."],
  });
});

// @spec DELIVERY-033
test('reviewed allowlist entries are well-formed and unique', async () => {
  const allowed = parseAllowlist(await readFile(new URL('../aot-warnings.allow.txt', import.meta.url), 'utf8'));
  assert.equal(new Set(allowed).size, allowed.length);
  for (const entry of allowed) assert.match(entry, /^IL\d{4}: \S/);
});
