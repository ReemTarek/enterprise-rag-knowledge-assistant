// Self-check for scripts/check-build-csp.mjs: runs against fixture directories, no build needed.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const script = fileURLToPath(new URL('./check-build-csp.mjs', import.meta.url));
const page = (head, body = '<app-root></app-root>') =>
  `<!doctype html><html><head><meta charset="utf-8"/>${head}</head><body>${body}</body></html>`;
const run = (indexHtml, css) => {
  const dir = mkdtempSync(join(tmpdir(), 'csp-'));
  if (indexHtml !== null) writeFileSync(join(dir, 'index.html'), indexHtml);
  if (css !== undefined) writeFileSync(join(dir, 'styles-ABC.css'), css);
  return spawnSync(process.execPath, [script, dir], { encoding: 'utf8' });
};

const clean = page(
  '<link rel="icon" href="favicon.ico"/><link rel="stylesheet" href="styles-ABC.css">',
  '<app-root></app-root><script src="main-ABC.js" type="module"></script>',
);

test('clean build output passes', () => assert.equal(run(clean, 'a{color:red}').status, 0));
test('inline script fails', () =>
  assert.equal(run(page('<script>document.x=1</script>')).status, 1));
test('inline script with attributes fails', () =>
  assert.equal(run(page('<script type="module">import("x")</script>')).status, 1));
test('script with src passes', () =>
  assert.equal(run(page('<script src="main.js" type="module"></script>')).status, 0));
test('inline event handler fails', () =>
  assert.equal(run(page('', '<body onload="x()">')).status, 1));
test('google fonts stylesheet fails', () =>
  assert.equal(
    run(page('<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Roboto">'))
      .status,
    1,
  ));
test('preconnect to another origin fails', () =>
  assert.equal(run(page('<link rel="preconnect" href="https://fonts.gstatic.com">')).status, 1));
test('protocol-relative external script fails', () =>
  assert.equal(run(page('<script src="//cdn.example.com/x.js"></script>')).status, 1));
test('external url in css fails', () =>
  assert.equal(run(clean, '@font-face{src:url(https://fonts.gstatic.com/x.woff2)}').status, 1));
test('external @import in css fails', () =>
  assert.equal(run(clean, '@import "https://fonts.googleapis.com/css";').status, 1));
test('data url in css passes', () =>
  assert.equal(run(clean, 'a{background:url(data:image/png;base64,AAAA)}').status, 0));
test('missing index.html fails', () => assert.equal(run(null).status, 1));
