// Structural checks of docker-compose.yml for the Qdrant services, on the RESOLVED configuration
// (`docker compose config --format json`, so anchors and interpolation are applied).
// Run: `node --test scripts/compose-config.test.mjs` (repo root) or `npm run test:compose` (frontend; part of lint).
// Skipped, with a visible reason, when the Docker Compose CLI is not available.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

function resolveCompose() {
  const run = spawnSync(
    'docker',
    ['compose', '--profile', 'dev', '--profile', 'deploy', 'config', '--format', 'json'],
    {
      cwd: repoRoot,
      encoding: 'utf8',
      maxBuffer: 16 * 1024 * 1024,
      env: { ...process.env, MSSQL_SA_PASSWORD: 'Test-Only_Passw0rd', JWT_SIGNING_KEY: '', SEED_ADMIN_PASSWORD: '' },
    },
  );
  if (run.error || run.status !== 0) return { error: run.error?.message ?? run.stderr.trim() };
  return { config: JSON.parse(run.stdout) };
}

const { config, error } = resolveCompose();
const skip = config ? false : `docker compose config unavailable: ${error}`;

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

test('qdrant services have a healthcheck, restart policy and dropped capabilities', { skip }, () => {
  for (const name of ['qdrant', 'vectordb']) {
    const svc = config.services[name];
    assert.ok(svc.healthcheck?.test?.join(' ').includes('/readyz'), `${name} healthcheck must call /readyz`);
    assert.equal(svc.restart, 'unless-stopped');
    assert.deepEqual(svc.cap_drop, ['ALL']);
  }
});

test('dev and deploy services share no network or volume', { skip }, () => {
  const devNetworks = Object.keys(config.services.qdrant.networks ?? {});
  const deployNetworks = Object.keys(config.services.vectordb.networks ?? {});
  assert.equal(devNetworks.filter((n) => deployNetworks.includes(n) && n !== 'default').length, 0);
  assert.ok(!deployNetworks.includes('default'));
});

test('no secret value is written into the compose file for qdrant', { skip }, () => {
  const env = config.services.qdrant.environment ?? {};
  assert.equal(env.QDRANT__SERVICE__API_KEY ?? '', '', 'the api key must come from .env, never the file');
});
