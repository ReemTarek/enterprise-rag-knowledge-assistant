// Fails (exit 1) if the production build output cannot run under a strict Content-Security-Policy
// (`script-src 'self'`, `font-src 'self'`, no third-party origins): an inline <script> (no src), an inline event handler
// attribute, or an external http(s)/protocol-relative URL in index.html or in the emitted CSS.
// Usage: node scripts/check-build-csp.mjs [dir=dist/enterprise-rag-web/browser]
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

const dir = process.argv[2] ?? 'dist/enterprise-rag-web/browser';
const problems = [];

const indexPath = join(dir, 'index.html');
if (!existsSync(indexPath)) {
  console.error(`check-build-csp: ${indexPath} not found (run "npm run build" first).`);
  process.exit(1);
}
const html = readFileSync(indexPath, 'utf8');

for (const m of html.matchAll(/<script\b([^>]*)>/gi)) {
  if (!/\bsrc\s*=/i.test(m[1])) problems.push(`inline <script> without src: ${m[0]}`);
}
for (const m of html.matchAll(/<[a-z][^>]*\s(on[a-z]+)\s*=/gi)) {
  problems.push(`inline event handler "${m[1]}" in: ${m[0].slice(0, 80)}`);
}
// Any attribute value that is an absolute or protocol-relative URL (links, scripts, preconnect, images ...).
for (const m of html.matchAll(
  /\s(?:href|src|action|data|poster|srcset)\s*=\s*["']?\s*((?:https?:)?\/\/[^"'\s>]+)/gi,
)) {
  problems.push(`external URL in index.html: ${m[1]}`);
}

for (const file of readdirSync(dir).filter((f) => f.endsWith('.css'))) {
  const css = readFileSync(join(dir, file), 'utf8');
  for (const m of css.matchAll(/url\(\s*["']?\s*((?:https?:)?\/\/[^)"'\s]+)/gi)) {
    problems.push(`external URL in ${file}: ${m[1]}`);
  }
  for (const m of css.matchAll(/@import\s+(?:url\(\s*)?["']?\s*((?:https?:)?\/\/[^"')\s;]+)/gi)) {
    problems.push(`external @import in ${file}: ${m[1]}`);
  }
}

if (problems.length) {
  console.error(`check-build-csp: build output is not CSP-friendly (${problems.length}):`);
  for (const p of problems) console.error(`  - ${p}`);
  process.exit(1);
}
console.log(
  `check-build-csp: ${indexPath} and CSS are clean (no inline script, no external origin).`,
);
