// Unit tests for the pure helpers of scripts/deploy-local.mjs (no Docker, no files).
// Run: `node --test scripts/deploy-local.test.mjs` (repo root) or `npm run test:deploy-helper` (frontend; part of lint).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  DEPLOY_KEYS,
  REQUIRED_SECRET_KEYS,
  SECRET_KEYS,
  generatePassword,
  generateSigningKey,
  isPlaceholder,
  parseEnv,
  updateEnvText,
  validateEnv,
  vectordbFailure,
  vectordbReady,
  workerFailure,
  workerRunning,
} from './deploy-local.mjs';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const example = readFileSync(path.join(repoRoot, '.env.example'), 'utf8');
const examples = parseEnv(example);

const good = () => ({
  MSSQL_SA_PASSWORD: generatePassword(28),
  JWT_SIGNING_KEY: generateSigningKey(),
  SEED_ADMIN_PASSWORD: generatePassword(24),
  WEB_PORT: '8080',
});

test('generated values pass validation (100 samples)', () => {
  for (let i = 0; i < 100; i++) assert.deepEqual(validateEnv(good(), examples), []);
});

test('generated passwords use the safe alphabet and contain every class', () => {
  for (let i = 0; i < 200; i++) {
    const p = generatePassword(24);
    assert.equal(p.length, 24);
    assert.match(p, /^[A-Za-z0-9_-]+$/);
    assert.match(p, /[A-Z]/);
    assert.match(p, /[a-z]/);
    assert.match(p, /[0-9]/);
    assert.match(p, /[-_]/);
  }
  assert.equal(generateSigningKey().length, 64);
});

test('.env.example as-is is REJECTED, naming every placeholder secret and the fix', () => {
  const problems = validateEnv(examples, examples);
  for (const key of ['MSSQL_SA_PASSWORD', 'JWT_SIGNING_KEY', 'SEED_ADMIN_PASSWORD']) {
    assert.ok(
      problems.some((p) => p.startsWith(`${key} is still the published .env.example placeholder`)),
      key,
    );
  }
  assert.ok(
    problems.every((p) => !p.includes('placeholder') || p.includes('deploy-local.mjs env')),
  );
});

test('placeholder detection: CHANGE_ME in any case, or equal to the example value', () => {
  assert.equal(isPlaceholder('xxchange_meyy', undefined), true);
  assert.equal(isPlaceholder('Same-Value1', 'Same-Value1'), true);
  assert.equal(isPlaceholder('Other-Value1', 'Same-Value1'), false);
  assert.equal(isPlaceholder('', undefined), false);
  const v = good();
  v.JWT_SIGNING_KEY = `x${'a'.repeat(40)}Change_Me`;
  assert.ok(validateEnv(v, examples).some((p) => p.startsWith('JWT_SIGNING_KEY is still')));
});

test('SA password complexity: >= 8 chars and 3 of 4 classes', () => {
  const check = (sa) => validateEnv({ ...good(), MSSQL_SA_PASSWORD: sa }, examples).join('\n');
  assert.match(check('Ab1-'), /SQL Server complexity/);
  assert.match(check('abcdefgh12'), /SQL Server complexity/); // 2 classes
  assert.doesNotMatch(check('abcdefgh12X'), /SQL Server complexity/); // 3 classes
  assert.doesNotMatch(check('abcdefgh-1'), /SQL Server complexity/); // lower, digit, symbol
});

test('hostile characters are rejected in SA, JWT and admin values', () => {
  for (const bad of ['$', '`', '"', "'", '\\', ' ']) {
    const v = good();
    v.MSSQL_SA_PASSWORD = `Abcdef1-${bad}x`;
    v.JWT_SIGNING_KEY = `${generateSigningKey()}${bad}`;
    v.SEED_ADMIN_PASSWORD = `Abcdefgh1234${bad}`;
    const problems = validateEnv(v, examples).join('\n');
    assert.match(problems, /MSSQL_SA_PASSWORD must not contain/, bad);
    assert.match(problems, /JWT_SIGNING_KEY must not contain/, bad);
    assert.match(problems, /SEED_ADMIN_PASSWORD must not contain/, bad);
  }
  const semi = validateEnv({ ...good(), MSSQL_SA_PASSWORD: 'Abcdef1-;x' }, examples).join('\n');
  assert.match(semi, /MSSQL_SA_PASSWORD must not contain/);
});

test('admin policy and short JWT key are reported', () => {
  const v = { ...good(), SEED_ADMIN_PASSWORD: 'alllowercase123', JWT_SIGNING_KEY: 'short' };
  const problems = validateEnv(v, examples).join('\n');
  assert.match(problems, /SEED_ADMIN_PASSWORD must be 12-128/);
  assert.match(problems, /JWT_SIGNING_KEY must be at least 32 bytes/);
});

test('updateEnvText: new file gets every deploy key', () => {
  const { text, added } = updateEnvText('', { examples });
  assert.deepEqual(
    added,
    DEPLOY_KEYS.map(([k]) => k),
  );
  assert.deepEqual(validateEnv(parseEnv(text), examples), []);
});

test('updateEnvText: replaces placeholder secrets in place, keeps comments, other values and CRLF', () => {
  const crlf = example.replace(/\r?\n/g, '\r\n');
  const { text, replaced, added } = updateEnvText(crlf, { examples, replacePlaceholders: true });
  assert.deepEqual(replaced.sort(), [
    'JWT_SIGNING_KEY',
    'MSSQL_SA_PASSWORD',
    'SEED_ADMIN_PASSWORD',
  ]);
  assert.deepEqual(added, []);
  const values = parseEnv(text);
  assert.deepEqual(validateEnv(values, examples), []);
  assert.equal(values.SEED_ADMIN_EMAIL, examples.SEED_ADMIN_EMAIL);
  assert.equal(values.WEB_PORT, examples.WEB_PORT);
  const before = crlf.split('\r\n');
  const after = text.split('\r\n');
  assert.equal(after.length, before.length, 'no lines added or removed');
  before.forEach((line, i) => {
    if (!/^(MSSQL_SA_PASSWORD|JWT_SIGNING_KEY|SEED_ADMIN_PASSWORD)=/.test(line))
      assert.equal(after[i], line);
  });
  assert.ok(!/(^|[^\r])\n/.test(text), 'CRLF preserved');
});

test('updateEnvText: without replacePlaceholders (up) placeholders stay; real values are never touched', () => {
  const kept = updateEnvText(example, { examples, replacePlaceholders: false });
  assert.deepEqual(kept.replaced, []);
  assert.equal(kept.text.replace(/\r\n/g, '\n'), example.replace(/\r\n/g, '\n'));

  const real = 'MSSQL_SA_PASSWORD=Real-Pass1_xyz\n# keep me\nOTHER=1\n';
  const r = updateEnvText(real, { examples, replacePlaceholders: true });
  assert.deepEqual(r.replaced, []);
  assert.ok(r.text.startsWith(real), 'existing lines unchanged; missing keys appended');
  assert.equal(parseEnv(r.text).MSSQL_SA_PASSWORD, 'Real-Pass1_xyz');
  assert.ok(r.added.includes('JWT_SIGNING_KEY'));
  assert.ok(!r.added.includes('MSSQL_SA_PASSWORD'));
});

test('updateEnvText: empty values are filled in place', () => {
  const { text, added } = updateEnvText('JWT_SIGNING_KEY=\n', { examples });
  assert.ok(added.includes('JWT_SIGNING_KEY'));
  assert.equal(text.split('\n')[0].length > 'JWT_SIGNING_KEY='.length, true);
  assert.equal((text.match(/^JWT_SIGNING_KEY=/gm) ?? []).length, 1);
});

test('worker verification: running is fine, restarting/exited is a failure, not-yet-created is still starting', () => {
  assert.equal(workerFailure({}), null);
  assert.equal(workerFailure({ worker: { state: 'created' } }), null);
  assert.equal(workerFailure({ worker: { state: 'running' } }), null);
  assert.equal(workerRunning({ worker: { state: 'running' } }), true);
  assert.equal(workerFailure({ worker: { state: 'running', health: 'starting' } }), null, 'starting is tolerated');
  assert.equal(workerRunning({ worker: { state: 'running', health: 'starting' } }), false, 'but not ready');
  assert.equal(workerRunning({ worker: { state: 'running', health: 'healthy' } }), true);
  assert.match(workerFailure({ worker: { state: 'running', health: 'unhealthy' } }), /worker is not running/);
  assert.equal(workerRunning({}), false, 'ready requires the worker to be running');
  assert.equal(workerRunning({ worker: { state: 'created' } }), false);
  for (const state of ['restarting', 'exited', 'dead', 'paused']) {
    assert.match(workerFailure({ worker: { state, exit: 139 } }), /worker is not running/, state);
    assert.equal(workerRunning({ worker: { state } }), false, state);
  }
  assert.match(workerFailure({ worker: { state: 'running', health: 'unhealthy' } }), /health=unhealthy/);
});

test('vectordb verification: starting is fine, exited/restarting/unhealthy is a failure, ready needs healthy', () => {
  assert.equal(vectordbFailure({}), null);
  assert.equal(vectordbFailure({ vectordb: { state: 'created' } }), null);
  assert.equal(vectordbFailure({ vectordb: { state: 'running', health: 'starting' } }), null);
  assert.equal(vectordbFailure({ vectordb: { state: 'running', health: 'healthy' } }), null);
  assert.equal(vectordbReady({ vectordb: { state: 'running', health: 'healthy' } }), true);
  assert.equal(vectordbReady({ vectordb: { state: 'running', health: 'starting' } }), false);
  assert.equal(vectordbReady({}), false, 'ready requires the vector database to be healthy');
  for (const state of ['restarting', 'exited', 'dead', 'paused']) {
    assert.match(vectordbFailure({ vectordb: { state, exit: 1 } }), /vectordb is not running/, state);
    assert.equal(vectordbReady({ vectordb: { state } }), false, state);
  }
  assert.match(vectordbFailure({ vectordb: { state: 'running', health: 'unhealthy' } }), /health=unhealthy/);
});

test('docker-compose.yml: worker gets the settings ValidateOnStart needs, still hardened', () => {
  const compose = readFileSync(path.join(repoRoot, 'docker-compose.yml'), 'utf8');
  const worker = compose.slice(compose.indexOf('\n  worker:'), compose.indexOf('\n  web:'));
  for (const key of ['Database__ConnectionString', 'Storage__Provider', 'Storage__Local__RootPath', 'MSSQL_SA_PASSWORD:?'])
    assert.ok(worker.includes(key), key);
  assert.ok(worker.includes('documents-data:/var/lib/enterprise-rag/documents'));
  assert.ok(worker.includes('<<: *hardening'));
});

test('vectordb verification: a vectordb service missing from compose ps is an immediate, clear error', () => {
  const others = { db: { state: 'running', health: 'healthy' }, api: { state: 'running', health: 'healthy' } };
  const message = vectordbFailure(others);
  assert.match(message, /vectordb/);
  assert.match(message, /missing|not (listed|defined)/i);
  assert.equal(vectordbFailure({}), null, 'an empty (failed) compose ps stays "still starting"');
  assert.equal(vectordbReady(others), false);
});

test('QDRANT_API_KEY is a secret for masking and the leak scan, but optional for validation', () => {
  assert.ok(SECRET_KEYS.includes('QDRANT_API_KEY'));
  assert.ok(!REQUIRED_SECRET_KEYS.includes('QDRANT_API_KEY'));
  assert.deepEqual(
    validateEnv({
      MSSQL_SA_PASSWORD: 'Str0ng-Passw0rd!x',
      JWT_SIGNING_KEY: 'k'.repeat(48),
      SEED_ADMIN_PASSWORD: 'Admin-Passw0rd-1234',
      WEB_PORT: '8080',
    }),
    [],
    'an unset QDRANT_API_KEY must not fail validation',
  );
  assert.match(
    validateEnv({ QDRANT_API_KEY: 'CHANGE_ME', MSSQL_SA_PASSWORD: 'Str0ng-Passw0rd!x', JWT_SIGNING_KEY: 'k'.repeat(48), SEED_ADMIN_PASSWORD: 'Admin-Passw0rd-1234', WEB_PORT: '8080' }).join('\n'),
    /QDRANT_API_KEY is still/,
  );
});
