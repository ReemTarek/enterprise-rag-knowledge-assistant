// Structural checks of docker-compose.yml for the Qdrant services, on the RESOLVED configuration
// (`docker compose config --format json`, so anchors and interpolation are applied).
// Run: `node --test scripts/compose-config.test.mjs` (repo root) or `npm run test:compose` (frontend; part of lint).
// The Docker Compose CLI is required: without it the tests FAIL (CI must never go green silently). To skip on a machine
// without Docker, opt in explicitly with COMPOSE_TEST_ALLOW_SKIP=1 (the skip reason is then visible in the output).
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

function resolveCompose(extraEnv = {}) {
  const run = spawnSync(
    'docker',
    ['compose', '--profile', 'dev', '--profile', 'deploy', 'config', '--format', 'json'],
    {
      cwd: repoRoot,
      encoding: 'utf8',
      maxBuffer: 16 * 1024 * 1024,
      // QDRANT_API_KEY is pinned here so the owner's shell or .env can never change what is asserted.
      env: { ...process.env, MSSQL_SA_PASSWORD: 'Test-Only_Passw0rd', JWT_SIGNING_KEY: '', SEED_ADMIN_PASSWORD: '', QDRANT_API_KEY: '', ...extraEnv },
    },
  );
  if (run.error || run.status !== 0) return { error: run.error?.message ?? run.stderr.trim() };
  return { config: JSON.parse(run.stdout) };
}

const { config, error } = resolveCompose();
const allowSkip = process.env.COMPOSE_TEST_ALLOW_SKIP === '1';
const skip = config ? false : allowSkip ? `docker compose config unavailable: ${error}` : false;

test('the Docker Compose CLI is available (set COMPOSE_TEST_ALLOW_SKIP=1 to skip these tests locally)', { skip: allowSkip ? 'COMPOSE_TEST_ALLOW_SKIP=1' : false }, () => {
  assert.ok(config, `docker compose config failed: ${error}`);
});

const IMAGE = /^qdrant\/qdrant:v\d+\.\d+\.\d+(-[a-z]+)?$/;

test('qdrant image tags are pinned (never latest, never a floating major)', { skip }, () => {
  for (const name of ['qdrant', 'vectordb']) {
    const image = config.services[name].image;
    assert.match(image, IMAGE, `${name} image ${image} must be an exact version tag`);
    assert.doesNotMatch(image, /latest|:dev|:master/);
  }
  assert.equal(config.services.qdrant.image, config.services.vectordb.image);
});

test('dev qdrant publishes only on 127.0.0.1', { skip }, () => {
  const ports = config.services.qdrant.ports;
  assert.ok(ports?.length > 0, 'dev qdrant must publish 6333');
  for (const p of ports) {
    assert.equal(p.host_ip, '127.0.0.1');
    assert.equal(p.target, 6333);
  }
  assert.deepEqual(config.services.qdrant.profiles, ['dev']);
});

test('deploy vectordb publishes no port and sits on the internal backend network only', { skip }, () => {
  const svc = config.services.vectordb;
  assert.equal(svc.ports, undefined);
  assert.deepEqual(svc.profiles, ['deploy']);
  assert.deepEqual(Object.keys(svc.networks), ['backend']);
  assert.equal(config.networks.backend.internal, true);
});

test('both qdrant services mount a named volume declared under volumes, and never the same one', { skip }, () => {
  const volumes = {};
  for (const name of ['qdrant', 'vectordb']) {
    const mounts = config.services[name].volumes ?? [];
    assert.equal(mounts.length, 1);
    assert.equal(mounts[0].type, 'volume');
    assert.equal(mounts[0].target, '/qdrant/storage');
    assert.ok(config.volumes[mounts[0].source], `${mounts[0].source} must be declared under volumes:`);
    volumes[name] = mounts[0].source;
  }
  assert.notEqual(volumes.qdrant, volumes.vectordb);
});

test('qdrant services have a healthcheck, restart policy, dropped capabilities and no-new-privileges', { skip }, () => {
  for (const name of ['qdrant', 'vectordb']) {
    const svc = config.services[name];
    assert.ok(svc.healthcheck?.test?.join(' ').includes('/readyz'), `${name} healthcheck must call /readyz`);
    assert.equal(svc.restart, 'unless-stopped');
    assert.deepEqual(svc.cap_drop, ['ALL']);
    assert.ok(svc.security_opt?.includes('no-new-privileges:true'), `${name} must set no-new-privileges`);
  }
});

test('dev and deploy services share no network or volume', { skip }, () => {
  const devNetworks = Object.keys(config.services.qdrant.networks ?? {});
  const deployNetworks = Object.keys(config.services.vectordb.networks ?? {});
  assert.equal(devNetworks.filter((n) => deployNetworks.includes(n) && n !== 'default').length, 0);
  assert.ok(!deployNetworks.includes('default'));
});

test('qdrant services never get an empty QDRANT__SERVICE__API_KEY (Qdrant warns "api_key is set but empty")', { skip }, () => {
  // QDRANT_API_KEY='' is forced by resolveCompose, so this does not depend on the owner's shell or .env.
  for (const name of ['qdrant', 'vectordb']) {
    const svc = config.services[name];
    assert.equal(svc.environment?.QDRANT__SERVICE__API_KEY, undefined, `${name} must not receive QDRANT__SERVICE__API_KEY from Compose`);
    assert.equal(svc.environment?.QDRANT_API_KEY ?? '', '', 'the api key must come from .env, never the file');
    const script = svc.entrypoint?.join(' ') ?? '';
    assert.match(script, /if \[ -n "\$\$?QDRANT_API_KEY" \]; then export QDRANT__SERVICE__API_KEY=/, `${name} must export the key only when it is non-empty`);
    assert.match(script, /exec \.\/entrypoint\.sh/);
  }
});

test('a configured QDRANT_API_KEY reaches both qdrant containers', { skip }, () => {
  const keyed = resolveCompose({ QDRANT_API_KEY: 'unit-test-key' });
  assert.ok(keyed.config, keyed.error);
  for (const name of ['qdrant', 'vectordb']) {
    assert.equal(keyed.config.services[name].environment.QDRANT_API_KEY, 'unit-test-key');
  }
});
