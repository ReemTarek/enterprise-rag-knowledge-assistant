// The CI job pre-pulls the Testcontainers images and the SQL Server service container; if one tag drifts from the tag the
// Compose stack and the Testcontainers fixtures use, CI silently pulls a different image (or none at all) at test time.
// This pins all places to one tag per image. Run: node --test scripts/image-pins.test.mjs
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const read = (p) => readFileSync(path.join(repoRoot, p), 'utf8');
const ci = read('.github/workflows/ci.yml');
const compose = read('docker-compose.yml');

const csFiles = (dir) =>
  readdirSync(path.join(repoRoot, dir)).flatMap((name) => {
    if (name === 'bin' || name === 'obj') return [];
    const rel = path.posix.join(dir, name);
    return statSync(path.join(repoRoot, rel)).isDirectory() ? csFiles(rel) : rel.endsWith('.cs') ? [rel] : [];
  });
const testSources = csFiles('tests').map((p) => [p, read(p)]);

/** Every distinct "<repo>:<tag>" of an image repository mentioned in the text. */
const tags = (text, repository) => {
  const found = new Set();
  for (const match of text.matchAll(new RegExp(`${repository.replace(/[/.]/g, '\\$&')}:([A-Za-z0-9._-]+)`, 'g'))) found.add(match[1]);
  return found;
};

for (const repository of ['mcr.microsoft.com/mssql/server', 'qdrant/qdrant']) {
  test(`${repository}: CI, Compose and the Testcontainers fixtures use one and the same tag`, () => {
    const fromCi = tags(ci, repository);
    const fromCompose = tags(compose, repository);
    const fromTests = new Set(testSources.flatMap(([, text]) => [...tags(text, repository)]));

    assert.ok(fromCi.size > 0, `${repository} is not mentioned in ci.yml`);
    assert.ok(fromCompose.size > 0, `${repository} is not mentioned in docker-compose.yml`);
    assert.ok(fromTests.size > 0, `${repository} is not mentioned in the test fixtures`);
    const all = new Set([...fromCi, ...fromCompose, ...fromTests]);
    assert.equal(all.size, 1, `${repository} tags differ: ci=[${[...fromCi]}] compose=[${[...fromCompose]}] tests=[${[...fromTests]}]`);
  });
}

test('the CI pre-pull list names both images', () => {
  const prePull = /for image in ([^;]+);/.exec(ci);
  assert.ok(prePull, 'pre-pull loop not found in ci.yml');
  assert.match(prePull[1], /mcr\.microsoft\.com\/mssql\/server:/);
  assert.match(prePull[1], /qdrant\/qdrant:/);
});
