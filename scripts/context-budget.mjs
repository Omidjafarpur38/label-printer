#!/usr/bin/env node
// Read-only token-budget estimator for always-loaded agent instruction files.
// Usage: node scripts/context-budget.mjs [--json]
// Note: tokens are approximated as chars/4; use for before/after comparison, not billing.
import { readFileSync, existsSync, statSync, readdirSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const always = ['AGENTS.md', 'CLAUDE.md', '.claude/CLAUDE.md'];
const rows = always.map((rel) => {
  const p = join(root, rel);
  const chars = existsSync(p) ? readFileSync(p, 'utf8').length : 0;
  return { file: rel, chars, approxTokens: Math.ceil(chars / 4) };
});
const loaded = rows.filter((r) => r.chars > 0);
const totalChars = loaded.reduce((n, r) => n + r.chars, 0);
const totalTokens = loaded.reduce((n, r) => n + r.approxTokens, 0);

const refDir = join(root, 'docs', 'agent-reference');
let ref = { files: 0, chars: 0 };
if (existsSync(refDir)) {
  for (const f of readdirSync(refDir)) {
    if (f.endsWith('.md')) {
      ref.files++;
      ref.chars += statSync(join(refDir, f)).size;
    }
  }
}

if (process.argv.includes('--json')) {
  console.log(JSON.stringify({ root, rows, totalChars, approxTokens: totalTokens, onDemandReference: ref }, null, 2));
} else {
  for (const r of loaded) console.log(`${r.file}\t${r.chars} chars\t~${r.approxTokens} tokens`);
  console.log(`always-loaded (if all present)\t${totalChars} chars\t~${totalTokens} tokens`);
  if (ref.files) console.log(`on-demand docs/agent-reference\t${ref.files} files\t${ref.chars} chars (not auto-loaded)`);
}
