#!/usr/bin/env node
// Local single-machine deployment of the whole stack with Docker Compose (profile `deploy`).
//
//   node scripts/deploy-local.mjs env               create .env with random secrets (adds only MISSING keys; never
//                                                   changes a value that is already set)
//   node scripts/deploy-local.mjs up [--no-build]   env + build + start + wait until the app answers through nginx
//   node scripts/deploy-local.mjs status            containers and health
//   node scripts/deploy-local.mjs logs [service]    recent logs (db, migrate, api, worker, web)
//   node scripts/deploy-local.mjs smoke             deployed smoke test (Playwright project `deployed`) against the stack
//   node scripts/deploy-local.mjs down              stop and remove the containers (data volumes kept)
//   node scripts/deploy-local.mjs reset --yes       ALSO delete the deploy data volumes (database, documents)
//
// Secrets are generated with a CSPRNG and written only to the git-ignored .env (mode 600 where supported); they are
// never printed. No dependencies: Node built-ins only; works the same from PowerShell, cmd and bash.

import { spawn, spawnSync } from 'node:child_process';
import { randomBytes, randomInt } from 'node:crypto';
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const envFile = path.join(repoRoot, '.env');
const webDir = path.join(repoRoot, 'frontend', 'enterprise-rag-web');
const isWindows = process.platform === 'win32';
const COMPOSE = ['compose', '--profile', 'deploy'];
const SERVICES = ['db', 'migrate', 'api', 'worker', 'web'];
const READY_TIMEOUT_MS = 10 * 60_000;

const log = (message) => console.log(`[deploy] ${message}`);
function fail(message, code = 1) {
  console.error(`[deploy] ERROR: ${message}`);
  process.exit(code);
}

// ---------------------------------------------------------------------------------------------------- secrets / .env

/** Letters, digits, `-` and `_`: safe in a connection string, in Compose interpolation, in a URL and in every shell. */
const ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_';

/**
 * Uniformly random password (crypto.randomInt, no modulo bias) that contains an upper-case letter, a lower-case letter,
 * a digit and a symbol (`-`/`_`): satisfies SQL Server's complexity rule and the app's password policy.
 */
export function generatePassword(length) {
  for (;;) {
    let value = '';
    for (let i = 0; i < length; i++) value += ALPHABET[randomInt(ALPHABET.length)];
    if (/[A-Z]/.test(value) && /[a-z]/.test(value) && /[0-9]/.test(value) && /[-_]/.test(value))
      return value;
  }
}

/** Values the deploy profile needs, in .env order. Functions generate a fresh secret; strings are plain defaults. */
const DEPLOY_KEYS = [
  ['MSSQL_SA_PASSWORD', () => generatePassword(28)],
  ['JWT_SIGNING_KEY', () => randomBytes(48).toString('base64url')],
  ['JWT_ISSUER', 'EnterpriseRag'],
  ['JWT_AUDIENCE', 'EnterpriseRag'],
  ['SEED_ADMIN_EMAIL', 'admin@local.test'],
  ['SEED_ADMIN_PASSWORD', () => generatePassword(24)],
  ['BIND_ADDRESS', '127.0.0.1'],
  ['WEB_PORT', '8080'],
  ['API_UPSTREAM', 'http://api:8080'],
];

function readEnvFile() {
  const values = {};
  if (!existsSync(envFile)) return values;
  for (const line of readFileSync(envFile, 'utf8').split(/\r?\n/)) {
    const m = /^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*?)\s*$/.exec(line);
    if (m) values[m[1]] = m[2].replace(/^(['"])(.*)\1$/, '$2');
  }
  return values;
}

/** Rejects values that would break the generated connection string or the app's startup validation. */
function validateEnv(values) {
  const problems = [];
  const sa = values.MSSQL_SA_PASSWORD ?? '';
  if (/[;'"$=\s]/.test(sa))
    problems.push(
      'MSSQL_SA_PASSWORD contains ; \' " $ = or whitespace (breaks the connection string / Compose).',
    );
  if (sa.length < 8) problems.push('MSSQL_SA_PASSWORD must have at least 8 characters.');
  if (Buffer.byteLength(values.JWT_SIGNING_KEY ?? '', 'utf8') < 32)
    problems.push('JWT_SIGNING_KEY must be at least 32 bytes.');
  const admin = values.SEED_ADMIN_PASSWORD ?? '';
  if (
    admin.length < 12 ||
    admin.length > 128 ||
    !/[A-Z]/.test(admin) ||
    !/[a-z]/.test(admin) ||
    !/[0-9]/.test(admin)
  )
    problems.push(
      'SEED_ADMIN_PASSWORD must be 12-128 characters with an upper-case letter, a lower-case letter and a digit.',
    );
  if (/\$/.test(admin))
    problems.push('SEED_ADMIN_PASSWORD must not contain $ (Compose interpolation).');
  if (!/^\d+$/.test(values.WEB_PORT ?? '')) problems.push('WEB_PORT must be a port number.');
  if (problems.length) fail(`${envFile} is not usable:\n  - ${problems.join('\n  - ')}`);
}

/** Creates .env, or appends the deploy keys it lacks. Never rewrites or reorders existing lines. */
function ensureEnv() {
  const existed = existsSync(envFile);
  const current = readEnvFile();
  const missing = DEPLOY_KEYS.filter(([key]) => !(key in current) || current[key] === '');
  if (missing.length) {
    const lines = missing.map(
      ([key, value]) => `${key}=${typeof value === 'function' ? value() : value}`,
    );
    const header = existed
      ? `\n# Added by scripts/deploy-local.mjs (deploy profile)\n`
      : '# Generated by scripts/deploy-local.mjs - git-ignored, NEVER commit. See .env.example for the meaning of each value.\n';
    if (existed) {
      const raw = readFileSync(envFile, 'utf8');
      appendFileSync(
        envFile,
        `${raw.endsWith('\n') || raw === '' ? '' : '\n'}${header}${lines.join('\n')}\n`,
      );
    } else {
      writeFileSync(envFile, `${header}${lines.join('\n')}\n`, { mode: 0o600 });
    }
    log(
      existed
        ? `Added ${missing.map(([k]) => k).join(', ')} to ${envFile} (existing values unchanged; secrets not shown).`
        : `Created ${envFile} with generated secrets (git-ignored; values not shown).`,
    );
  } else {
    log(`${envFile} already has every deploy setting (unchanged).`);
  }
  const values = readEnvFile();
  validateEnv(values);
  return values;
}

// ------------------------------------------------------------------------------------------------------------ docker

function docker(args, { capture = false, env } = {}) {
  const r = spawnSync('docker', args, {
    cwd: repoRoot,
    stdio: capture ? ['ignore', 'pipe', 'pipe'] : 'inherit',
    encoding: 'utf8',
    env: env ?? process.env,
  });
  if (r.error) return { ok: false, status: -1, stdout: '', stderr: r.error.message };
  return {
    ok: r.status === 0,
    status: r.status ?? 1,
    stdout: r.stdout ?? '',
    stderr: r.stderr ?? '',
  };
}

function checkDocker() {
  const info = docker(['info', '--format', '{{.ServerVersion}}'], { capture: true });
  if (!info.ok) {
    fail(
      info.status === -1
        ? 'The docker CLI was not found. Install Docker Desktop (Windows/macOS) or Docker Engine + Compose plugin (Linux).'
        : 'Docker is not running (docker info failed). Start Docker Desktop / the Docker service and retry.',
    );
  }
  const compose = docker(['compose', 'version', '--short'], { capture: true });
  if (!compose.ok) fail('Docker Compose v2 is required (`docker compose version` failed).');
  log(`Docker ${info.stdout.trim()}, Compose ${compose.stdout.trim()}.`);
}

/** Environment for compose: image labels get the current git revision unless .env/env sets one. */
function composeEnv() {
  const env = { ...process.env };
  if (!env.GIT_REVISION && !readEnvFile().GIT_REVISION) {
    const git = spawnSync('git', ['rev-parse', '--short', 'HEAD'], {
      cwd: repoRoot,
      encoding: 'utf8',
    });
    if (git.status === 0) env.GIT_REVISION = git.stdout.trim();
  }
  return env;
}

/** Health per service from `docker compose ps` (JSON lines or one array, depending on the Compose version). */
function serviceStates() {
  const r = docker([...COMPOSE, 'ps', '--all', '--format', 'json'], { capture: true });
  if (!r.ok) return {};
  const text = r.stdout.trim();
  if (!text) return {};
  let rows;
  try {
    rows = text.startsWith('[') ? JSON.parse(text) : text.split(/\r?\n/).map((l) => JSON.parse(l));
  } catch {
    return {};
  }
  return Object.fromEntries(
    rows.map((row) => [row.Service, { state: row.State, health: row.Health, exit: row.ExitCode }]),
  );
}

const delay = (ms) => new Promise((r) => setTimeout(r, ms));

function webUrl(values) {
  const bind = values.BIND_ADDRESS || '127.0.0.1';
  const host = bind === '0.0.0.0' || bind === '127.0.0.1' || bind === '::' ? '127.0.0.1' : bind;
  return {
    probe: `http://${host}:${values.WEB_PORT}`,
    display: `http://localhost:${values.WEB_PORT}`,
  };
}

async function httpStatus(url) {
  try {
    const res = await fetch(url, { signal: AbortSignal.timeout(5000) });
    return res.status;
  } catch {
    return 0;
  }
}

async function waitReady(values) {
  const { probe } = webUrl(values);
  const deadline = Date.now() + READY_TIMEOUT_MS;
  let lastReport = 0;
  for (;;) {
    const states = serviceStates();
    if (states.migrate?.state === 'exited' && states.migrate.exit !== 0)
      fail(
        `migrate exited with ${states.migrate.exit}. See: node scripts/deploy-local.mjs logs migrate`,
      );
    const status = states.web?.health === 'healthy' ? await httpStatus(`${probe}/health/ready`) : 0;
    if (status === 200) return;
    if (Date.now() > deadline) {
      fail(
        `The stack was not ready within ${READY_TIMEOUT_MS / 60_000} min. Inspect: node scripts/deploy-local.mjs status / logs api`,
      );
    }
    if (Date.now() - lastReport > 10_000) {
      lastReport = Date.now();
      const summary = SERVICES.map(
        (s) => `${s}=${states[s] ? states[s].health || states[s].state : '-'}`,
      ).join(' ');
      log(`waiting: ${summary}${status ? ` ready=${status}` : ''}`);
    }
    await delay(2000);
  }
}

// ---------------------------------------------------------------------------------------------------------- commands

async function up(options) {
  const values = ensureEnv();
  checkDocker();
  const started = Date.now();
  const args = [...COMPOSE, 'up', '-d', ...(options.has('--no-build') ? [] : ['--build'])];
  log(`docker ${args.join(' ')}  (first build: several minutes)`);
  const r = docker(args, { env: composeEnv() });
  if (!r.ok)
    fail(
      `docker compose up failed (exit ${r.status}). See: node scripts/deploy-local.mjs status / logs`,
    );
  await waitReady(values);
  const { display } = webUrl(values);
  log(`Ready after ${Math.round((Date.now() - started) / 1000)} s: ${display}`);
  log(
    `Sign in as ${values.SEED_ADMIN_EMAIL}. The initial password is SEED_ADMIN_PASSWORD in ${envFile}`,
  );
  log('(the first sign-in forces a password change; afterwards that .env value no longer works).');
  if (!['127.0.0.1', 'localhost', '::1'].includes(values.BIND_ADDRESS))
    log(`WARNING: BIND_ADDRESS=${values.BIND_ADDRESS} exposes plain HTTP beyond this machine.`);
}

function smoke() {
  const values = readEnvFile();
  if (!values.SEED_ADMIN_PASSWORD)
    fail(`No SEED_ADMIN_PASSWORD in ${envFile}. Run: node scripts/deploy-local.mjs up`);
  if (!existsSync(path.join(webDir, 'node_modules')))
    fail(
      `Install the frontend dependencies first: cd ${webDir} && npm ci && npx playwright install chromium`,
    );
  const env = {
    ...process.env,
    E2E_BASE_URL: process.env.E2E_BASE_URL || webUrl(values).display,
    E2E_ADMIN_EMAIL: process.env.E2E_ADMIN_EMAIL || values.SEED_ADMIN_EMAIL || 'admin@local.test',
    E2E_ADMIN_PASSWORD: process.env.E2E_ADMIN_PASSWORD || values.SEED_ADMIN_PASSWORD,
  };
  log(
    `Running the deployed smoke test against ${env.E2E_BASE_URL} as ${env.E2E_ADMIN_EMAIL} (password not shown).`,
  );
  // npm is a .cmd shim on Windows, which Node only starts through a shell; the command line is fixed (no user input).
  const child = spawn(
    isWindows ? 'npm run e2e:deployed' : 'npm',
    isWindows ? [] : ['run', 'e2e:deployed'],
    {
      cwd: webDir,
      env,
      stdio: 'inherit',
      shell: isWindows,
    },
  );
  child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
}

function usage(code = 0) {
  console.log(`Usage: node scripts/deploy-local.mjs <command>
  env               create .env with random secrets (only adds missing keys)
  up [--no-build]   create .env if needed, build, start and wait until the app is ready
  status            containers and health
  logs [service]    recent logs (${SERVICES.join(', ')})
  smoke             deployed smoke test (Playwright) against the running stack
  down              stop and remove containers (data kept)
  reset --yes       stop and DELETE the deploy data volumes (database, documents)`);
  process.exit(code);
}

async function main() {
  const [command, ...rest] = process.argv.slice(2);
  const options = new Set(rest.filter((a) => a.startsWith('--')));
  const positional = rest.filter((a) => !a.startsWith('--'));
  const allowed = { up: ['--no-build'], reset: ['--yes'] };
  for (const o of options) {
    if (!(allowed[command] ?? []).includes(o)) fail(`Unknown option ${o} for "${command}".`);
  }
  switch (command) {
    case 'env':
      ensureEnv();
      return;
    case 'up':
      return up(options);
    case 'down':
      checkDocker();
      process.exit(docker([...COMPOSE, 'down']).status);
      return;
    case 'reset':
      if (!options.has('--yes'))
        fail(
          'reset deletes the deploy database and documents. Re-run with --yes to confirm: node scripts/deploy-local.mjs reset --yes',
        );
      checkDocker();
      process.exit(docker([...COMPOSE, 'down', '-v']).status);
      return;
    case 'logs': {
      if (positional[0] && !SERVICES.includes(positional[0]))
        fail(`Unknown service ${positional[0]}. One of: ${SERVICES.join(', ')}`);
      checkDocker();
      process.exit(
        docker([...COMPOSE, 'logs', '--no-color', '--tail', '200', ...positional.slice(0, 1)])
          .status,
      );
      return;
    }
    case 'status':
      checkDocker();
      process.exit(docker([...COMPOSE, 'ps', '--all']).status);
      return;
    case 'smoke':
      return smoke();
    case undefined:
    case 'help':
    case '--help':
    case '-h':
      return usage(0);
    default:
      console.error(`[deploy] ERROR: unknown command "${command}".`);
      return usage(2);
  }
}

main().catch((error) => fail(error instanceof Error ? error.message : String(error)));
