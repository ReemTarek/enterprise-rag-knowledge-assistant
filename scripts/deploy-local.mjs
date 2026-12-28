#!/usr/bin/env node
// Local single-machine deployment of the whole stack with Docker Compose (profile `deploy`).
//
//   node scripts/deploy-local.mjs env               create .env with random secrets, add missing keys and REPLACE
//                                                   placeholder secrets (values containing CHANGE_ME or equal to the
//                                                   .env.example value); never touches any other value
//   node scripts/deploy-local.mjs up [--no-build]   (adds missing keys) + validate + build + start + wait until ready;
//                                                   refuses placeholder or unsafe secrets
//   node scripts/deploy-local.mjs status            containers and health
//   node scripts/deploy-local.mjs logs [service]    recent logs (db, migrate, api, worker, web, vectordb)
//   node scripts/deploy-local.mjs smoke             deployed smoke test (Playwright project `deployed`) against the stack
//   node scripts/deploy-local.mjs down              stop and remove the containers (data volumes kept)
//   node scripts/deploy-local.mjs reset --yes       ALSO delete the deploy data volumes (database, documents)
//
// Secrets are generated with a CSPRNG and written only to the git-ignored .env (mode 600 where supported); they are
// never printed. No dependencies: Node built-ins only; works the same from PowerShell, cmd and bash.
// The pure helpers are exported for scripts/deploy-local.test.mjs (`node --test scripts/deploy-local.test.mjs`).

import { spawn, spawnSync } from 'node:child_process';
import { randomBytes, randomInt } from 'node:crypto';
import { chmodSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const envFile = path.join(repoRoot, '.env');
const exampleFile = path.join(repoRoot, '.env.example');
const webDir = path.join(repoRoot, 'frontend', 'enterprise-rag-web');
const isWindows = process.platform === 'win32';
const COMPOSE = ['compose', '--profile', 'deploy'];
const WORKER_SETTLE_SAMPLES = 5;
const SERVICES = ['db', 'migrate', 'api', 'worker', 'web', 'vectordb'];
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

/** 48 random bytes, base64url (64 characters). */
export const generateSigningKey = () => randomBytes(48).toString('base64url');

/** Secrets the deployment cannot start without (generated, and replaced when they are placeholders). */
export const REQUIRED_SECRET_KEYS = ['MSSQL_SA_PASSWORD', 'JWT_SIGNING_KEY', 'SEED_ADMIN_PASSWORD'];

/** Every secret that must be masked in CI and scanned for in logs; QDRANT_API_KEY is optional (empty = no key). */
export const SECRET_KEYS = [...REQUIRED_SECRET_KEYS, 'QDRANT_API_KEY'];

/** Values the deploy profile needs, in .env order. Functions generate a fresh secret; strings are plain defaults. */
export const DEPLOY_KEYS = [
  ['MSSQL_SA_PASSWORD', () => generatePassword(28)],
  ['JWT_SIGNING_KEY', generateSigningKey],
  ['JWT_ISSUER', 'EnterpriseRag'],
  ['JWT_AUDIENCE', 'EnterpriseRag'],
  ['SEED_ADMIN_EMAIL', 'admin@local.test'],
  ['SEED_ADMIN_PASSWORD', () => generatePassword(24)],
  ['BIND_ADDRESS', '127.0.0.1'],
  ['WEB_PORT', '8080'],
  ['API_UPSTREAM', 'http://api:8080'],
];

const LINE = /^(\s*)([A-Za-z_][A-Za-z0-9_]*)(\s*=\s*)(.*?)(\s*)$/;
const unquote = (v) => v.replace(/^(['"])(.*)\1$/, '$2');

/** KEY=value pairs of a .env text (comments and blank lines ignored; surrounding quotes removed). */
export function parseEnv(text) {
  const values = {};
  for (const line of text.split(/\r?\n/)) {
    const m = LINE.exec(line);
    if (m) values[m[2]] = unquote(m[4]);
  }
  return values;
}

/** A value copied from .env.example: contains CHANGE_ME (any case) or equals that file's value for the key. */
export function isPlaceholder(value, exampleValue) {
  return /change_me/i.test(value ?? '') || (!!exampleValue && value === exampleValue);
}

/**
 * Pure .env update. Appends missing/empty keys and (when `replacePlaceholders`) replaces placeholder SECRET values in
 * place, keeping every other line, comment and the line-ending style. Never changes a non-placeholder value.
 */
export function updateEnvText(
  text,
  { examples = {}, replacePlaceholders = false, keys = DEPLOY_KEYS } = {},
) {
  const eol = text.includes('\r\n') ? '\r\n' : '\n';
  const gen = Object.fromEntries(keys);
  const make = (key) => (typeof gen[key] === 'function' ? gen[key]() : gen[key]);
  const seen = new Set();
  const replaced = [];
  const added = [];
  const lines = text === '' ? [] : text.split(/\r?\n/);
  if (lines.length && lines[lines.length - 1] === '') lines.pop();
  const out = lines.map((line) => {
    const m = LINE.exec(line);
    if (!m || !(m[2] in gen)) return line;
    const key = m[2];
    const value = unquote(m[4]);
    seen.add(key);
    if (value === '') {
      added.push(key);
      return `${m[1]}${key}${m[3]}${make(key)}`;
    }
    if (replacePlaceholders && SECRET_KEYS.includes(key) && isPlaceholder(value, examples[key])) {
      replaced.push(key);
      return `${m[1]}${key}${m[3]}${make(key)}`;
    }
    return line;
  });
  const missing = keys.map(([k]) => k).filter((k) => !seen.has(k));
  if (missing.length) {
    if (out.length) out.push('', '# Added by scripts/deploy-local.mjs (deploy profile)');
    else
      out.push(
        '# Generated by scripts/deploy-local.mjs - git-ignored, NEVER commit. See .env.example for the meaning of each value.',
      );
    for (const key of missing) out.push(`${key}=${make(key)}`);
    added.push(...missing);
  }
  return { text: `${out.join(eol)}${eol}`, added, replaced };
}

/** Characters that break Compose interpolation (`$`), quoting or shells. */
const HOSTILE = /[$`"'\\\s]/;

/** Problems that would make the deployment insecure or fail at startup (empty array = usable). Pure. */
export function validateEnv(values, examples = {}) {
  const problems = [];
  const fix =
    'run `node scripts/deploy-local.mjs env` (replaces placeholder secrets with random values in place) or set a real value yourself';
  for (const key of SECRET_KEYS) {
    if (isPlaceholder(values[key], examples[key]))
      problems.push(`${key} is still the published .env.example placeholder: ${fix}.`);
  }
  const sa = values.MSSQL_SA_PASSWORD ?? '';
  if (HOSTILE.test(sa) || sa.includes(';'))
    problems.push(
      'MSSQL_SA_PASSWORD must not contain $ ` " \' \\ ; or whitespace (Compose interpolation / connection string).',
    );
  const classes = [/[A-Z]/, /[a-z]/, /[0-9]/, /[^A-Za-z0-9]/].filter((r) => r.test(sa)).length;
  if (sa.length < 8 || classes < 3)
    problems.push(
      'MSSQL_SA_PASSWORD does not meet SQL Server complexity (at least 8 characters and 3 of: upper-case, lower-case, digit, symbol); SQL Server would refuse to start.',
    );
  const jwt = values.JWT_SIGNING_KEY ?? '';
  if (Buffer.byteLength(jwt, 'utf8') < 32)
    problems.push('JWT_SIGNING_KEY must be at least 32 bytes.');
  if (HOSTILE.test(jwt))
    problems.push('JWT_SIGNING_KEY must not contain $ ` " \' \\ or whitespace.');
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
  if (HOSTILE.test(admin))
    problems.push('SEED_ADMIN_PASSWORD must not contain $ ` " \' \\ or whitespace.');
  if (!/^\d+$/.test(values.WEB_PORT ?? '')) problems.push('WEB_PORT must be a port number.');
  return problems;
}

const readText = (file) => (existsSync(file) ? readFileSync(file, 'utf8') : '');
const readEnvFile = () => parseEnv(readText(envFile));
const exampleValues = () => parseEnv(readText(exampleFile));

/** Best effort: restrict .env to the owner (no-op on Windows). */
function restrictMode() {
  try {
    chmodSync(envFile, 0o600);
  } catch {
    /* not supported on this platform/file system */
  }
}

/**
 * Creates .env (exclusive create: never overwrites a file that appears concurrently) or updates it in place: missing
 * keys appended, and with `replacePlaceholders` (the `env` command) placeholder secrets replaced. Then validates.
 */
function ensureEnv({ replacePlaceholders }) {
  const examples = exampleValues();
  let created = false;
  try {
    const { text } = updateEnvText('', { examples });
    writeFileSync(envFile, text, { mode: 0o600, flag: 'wx' });
    created = true;
    log(`Created ${envFile} with generated secrets (git-ignored; values not shown).`);
  } catch (error) {
    if (error?.code !== 'EEXIST') fail(`Cannot write ${envFile}: ${error?.message ?? error}`);
  }
  if (!created) {
    const before = readFileSync(envFile, 'utf8');
    const { text, added, replaced } = updateEnvText(before, { examples, replacePlaceholders });
    if (added.length || replaced.length) {
      writeFileSync(envFile, text);
      restrictMode();
      if (added.length) log(`Added ${added.join(', ')} to ${envFile} (secrets not shown).`);
      if (replaced.length) {
        log(
          `Replaced placeholder ${replaced.join(', ')} in ${envFile} with random values (not shown).`,
        );
        if (replaced.includes('MSSQL_SA_PASSWORD'))
          log(
            'NOTE: a SQL data volume created with the old SA password keeps it; if one exists, reset it (data loss): node scripts/deploy-local.mjs reset --yes',
          );
      }
    } else {
      log(`${envFile} already has every deploy setting (unchanged).`);
    }
  }
  const values = readEnvFile();
  const problems = validateEnv(values, examples);
  if (problems.length) fail(`${envFile} is not usable:\n  - ${problems.join('\n  - ')}`);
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
  if (r.error) {
    if (!capture)
      fail(`Could not run docker (${r.error.code ?? 'error'}). Is Docker installed and on PATH?`);
    return { ok: false, status: -1, stdout: '', stderr: r.error.message };
  }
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

/**
 * The worker has no endpoint, so "up" is judged on container state and its heartbeat health check (starting is
 * tolerated but not ready, unhealthy is a failure): running is good, created/missing is still
 * starting (it waits for db + migrate), anything else (restarting, exited, dead, paused...) is a failure. Returns a
 * message for a failure, otherwise null.
 */
export function workerFailure(states) {
  const w = states.worker;
  if (!w || w.state === 'created') return null;
  if (w.state === 'running' && (!w.health || w.health === 'healthy' || w.health === 'starting')) return null;
  return `worker is not running (state=${w.state}${w.health ? `, health=${w.health}` : ''}${w.exit ? `, exit=${w.exit}` : ''}). See: node scripts/deploy-local.mjs logs worker`;
}

/** True once the worker container is running (the stack is only "up" when this holds). */
export const workerRunning = (states) =>
  states.worker?.state === 'running' && states.worker.health !== 'starting' && workerFailure(states) === null;

/**
 * Qdrant (service `vectordb`) has a healthcheck: starting is fine, running+healthy is ready, anything else (restarting,
 * exited, dead, paused, unhealthy) is a failure. Returns a message for a failure, otherwise null.
 */
export function vectordbFailure(states) {
  const v = states.vectordb;
  if (!v) {
    // `compose ps` returned services but not this one: it is not defined for this profile (an empty answer means ps itself failed).
    return Object.keys(states).length > 0
      ? 'vectordb is missing from `docker compose ps` (the deploy profile of docker-compose.yml must define the vectordb service). See: node scripts/deploy-local.mjs status'
      : null;
  }
  if (v.state === 'created') return null;
  if (v.state === 'running' && (!v.health || v.health === 'healthy' || v.health === 'starting')) return null;
  return `vectordb is not running (state=${v.state}${v.health ? `, health=${v.health}` : ''}${v.exit ? `, exit=${v.exit}` : ''}). See: node scripts/deploy-local.mjs logs vectordb`;
}

/** True once Qdrant reports healthy (the stack is only "up" when this holds). */
export const vectordbReady = (states) => states.vectordb?.state === 'running' && states.vectordb.health === 'healthy';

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
    const workerProblem = workerFailure(states);
    if (workerProblem) fail(workerProblem);
    const vectordbProblem = vectordbFailure(states);
    if (vectordbProblem) fail(vectordbProblem);
    const status = states.web?.health === 'healthy' ? await httpStatus(`${probe}/health/ready`) : 0;
    if (status === 200 && workerRunning(states) && vectordbReady(states)) {
      // A crash-looping container alternates running/restarting: it must stay running through a short settle window.
      for (let i = 0; i < WORKER_SETTLE_SAMPLES; i++) {
        await delay(2000);
        const again = serviceStates();
        const problem =
          workerFailure(again) ??
          (workerRunning(again) ? null : 'worker is not running') ??
          vectordbFailure(again);
        if (problem) fail(problem);
      }
      return;
    }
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
  // `up` never replaces existing values: a placeholder secret is refused with instructions (validateEnv).
  const values = ensureEnv({ replacePlaceholders: false });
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
  child.on('error', (error) =>
    fail(`Could not start npm (${error.code ?? 'error'}). Is Node/npm on PATH?`),
  );
  child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
}

function usage(code = 0) {
  console.log(`Usage: node scripts/deploy-local.mjs <command>
  env               create .env with random secrets; add missing keys; replace placeholder secrets
  up [--no-build]   create .env if needed, validate, build, start and wait until the app is ready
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
      ensureEnv({ replacePlaceholders: true });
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

// Run only as a program, not when imported by the tests.
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((error) => fail(error instanceof Error ? error.message : String(error)));
}
