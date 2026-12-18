#!/usr/bin/env node
// Starts the backend half of the E2E stack: SQL Server (Docker Compose) -> migrations -> API in Release.
// The Angular dev server is started by Playwright (`webServer` in playwright.config.ts).
//
//   npm run e2e:stack                 local: start SQL if needed, migrate, run the API until Ctrl+C
//   npm run e2e:stack -- --down       also stop the SQL container on exit (the data volume is kept)
//   npm run e2e:stack -- --fresh      drop the dev SQL data volume first (docker compose --profile dev down -v) and
//                                     new credentials (the `deploy` profile stack and its volumes are not touched)
//   npm run e2e:stack -- --ci         CI: no Docker; SQL must be reachable; Database__ConnectionString from env
//
// The API it starts gets RateLimit__LoginPermitsPerMinute=1000 and RateLimit__RefreshPermitsPerMinute=3000 (the whole
// suite shares one client IP). A CI job that starts the API by itself must set the same two variables.
//
// Document files: the API gets Storage__Provider=Local and Storage__Local__RootPath pointing at a fresh temp directory
// created for this stack run and removed when the stack stops (the API refuses to start without a storage root). A CI
// job that starts the API by itself must set the same variables. Uploads are rate limited per user (20/min in
// production); the E2E run raises it (RateLimit__UploadPermitsPerMinute=1000).
//
// Secrets (SA password, JWT key, E2E admin passwords) are generated per machine/run and never printed. The E2E
// credentials go to the git-ignored e2e/.auth/stack.env.json so the Playwright run can read them.
// No dependencies: Node built-ins only; works on Windows and Linux.

import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(here, '..');
const repoRoot = path.resolve(webRoot, '..', '..');
const apiProjectDir = path.join(repoRoot, 'src', 'EnterpriseRag.API');
const authDir = path.join(webRoot, 'e2e', '.auth');
const stackEnvFile = path.join(authDir, 'stack.env.json');
const dotEnvFile = path.join(repoRoot, '.env');
const isWindows = process.platform === 'win32';

const args = new Set(process.argv.slice(2));
const ci = args.has('--ci');
const down = args.has('--down');
const fresh = args.has('--fresh');
for (const a of args) {
  if (!['--ci', '--down', '--fresh'].includes(a))
    fail(`Unknown option ${a}. Use --ci, --down or --fresh.`);
}
if (ci && fresh) fail('--fresh needs Docker and cannot be combined with --ci.');

const apiUrl = (process.env.E2E_API_URL || 'http://127.0.0.1:5180').replace(/\/$/, '');
const sqlHost = process.env.E2E_SQL_HOST || '127.0.0.1';
const sqlPort = Number(process.env.E2E_SQL_PORT || 1433);
/** A dedicated database, so the suite never touches the developer's `EnterpriseRag` data on the same server. */
const dbName = process.env.E2E_DB_NAME || 'EnterpriseRagE2e';

function log(message) {
  console.log(`[e2e-stack] ${message}`);
}

function fail(message) {
  console.error(`[e2e-stack] ERROR: ${message}`);
  process.exit(1);
}

/** Strong random password: base64url body plus guaranteed upper/lower/digit/symbol (SQL Server and app policy). */
function strongPassword(bytes = 24) {
  return `Aa1!${randomBytes(bytes).toString('base64url')}`;
}

function run(command, commandArgs, options = {}) {
  const result = spawnSync(command, commandArgs, {
    cwd: repoRoot,
    stdio: options.capture ? ['ignore', 'pipe', 'pipe'] : 'inherit',
    env: options.env ?? process.env,
    encoding: 'utf8',
    shell: false,
  });
  if (result.error) return { ok: false, stdout: '', stderr: String(result.error.message) };
  return { ok: result.status === 0, stdout: result.stdout ?? '', stderr: result.stderr ?? '' };
}

function tcpReachable(host, port, timeoutMs = 2000) {
  return new Promise((resolve) => {
    const socket = net.connect({ host, port });
    const done = (ok) => {
      socket.destroy();
      resolve(ok);
    };
    socket.setTimeout(timeoutMs, () => done(false));
    socket.once('connect', () => done(true));
    socket.once('error', () => done(false));
  });
}

const delay = (ms) => new Promise((r) => setTimeout(r, ms));

function readDotEnv() {
  if (!existsSync(dotEnvFile)) return {};
  const values = {};
  for (const line of readFileSync(dotEnvFile, 'utf8').split(/\r?\n/)) {
    const m = /^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*)\s*$/.exec(line);
    if (m) values[m[1]] = m[2].replace(/^(['"])(.*)\1$/, '$2');
  }
  return values;
}

function readStackEnv() {
  if (!existsSync(stackEnvFile)) return null;
  try {
    return JSON.parse(readFileSync(stackEnvFile, 'utf8'));
  } catch {
    fail(
      `${stackEnvFile} is not valid JSON; delete it (and use --fresh if the database already has users).`,
    );
  }
}

function dockerAvailable() {
  return run('docker', ['info', '--format', '{{.ServerVersion}}'], { capture: true }).ok;
}

function sqlContainerId() {
  const r = run('docker', ['compose', 'ps', '-q', 'sqlserver'], { capture: true });
  return r.ok ? r.stdout.trim() : '';
}

async function waitForSqlHealthy(timeoutMs = 180_000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const id = sqlContainerId();
    if (id) {
      const r = run('docker', ['inspect', '--format', '{{.State.Health.Status}}', id], {
        capture: true,
      });
      if (r.ok && r.stdout.trim() === 'healthy') return;
    }
    await delay(2000);
  }
  fail(
    'SQL Server container did not become healthy within 180 s (see `docker compose logs sqlserver`).',
  );
}

/** Number of rows in Users of the E2E database, via sqlcmd inside the container; null if unknown. */
function countUsers(saPassword) {
  const id = sqlContainerId();
  if (!id) return null;
  const query = `SET NOCOUNT ON; IF DB_ID('${dbName}') IS NULL SELECT -1 ELSE IF OBJECT_ID('${dbName}.dbo.Users') IS NULL SELECT -1 ELSE SELECT COUNT(*) FROM [${dbName}].dbo.Users`;
  // The password travels in the environment (SQLCMDPASSWORD), not on a command line.
  const r = run(
    'docker',
    [
      'exec',
      '-e',
      'SQLCMDPASSWORD',
      id,
      '/opt/mssql-tools18/bin/sqlcmd',
      '-C',
      '-S',
      'localhost',
      '-U',
      'sa',
      '-h',
      '-1',
      '-W',
      '-Q',
      query,
    ],
    { capture: true, env: { ...process.env, SQLCMDPASSWORD: saPassword } },
  );
  if (!r.ok) return null;
  const n = Number.parseInt(r.stdout.trim(), 10);
  return Number.isNaN(n) ? null : n;
}

async function ensureSql() {
  if (ci) {
    if (!(await tcpReachable(sqlHost, sqlPort)))
      fail(`--ci: SQL Server is not reachable on ${sqlHost}:${sqlPort}.`);
    if (!process.env.Database__ConnectionString)
      fail('--ci: Database__ConnectionString must be set.');
    log(`SQL Server reachable on ${sqlHost}:${sqlPort}.`);
    return { connectionString: process.env.Database__ConnectionString, saPassword: null };
  }

  const docker = dockerAvailable();
  if (fresh) {
    if (!docker) fail('--fresh needs Docker.');
    // The dev SQL service has the Compose profile `dev`: a profile-less `down` would not touch it.
    log(
      '--fresh: removing the dev SQL container and its data volume (docker compose --profile dev down -v).',
    );
    if (!run('docker', ['compose', '--profile', 'dev', 'down', '-v']).ok)
      fail('docker compose --profile dev down -v failed.');
    rmSync(stackEnvFile, { force: true });
  }

  let saPassword = readDotEnv().MSSQL_SA_PASSWORD || null;
  if (!(await tcpReachable(sqlHost, sqlPort))) {
    if (!docker)
      fail(
        `SQL Server is not reachable on ${sqlHost}:${sqlPort} and Docker is not available. Start Docker Desktop.`,
      );
    // Only here (the Compose container is about to be created) may a missing .env be generated: the password must
    // be the one the new container is initialised with, never a guess for a server that already runs.
    if (!existsSync(dotEnvFile)) {
      writeFileSync(dotEnvFile, `MSSQL_SA_PASSWORD=${strongPassword()}\n`, { mode: 0o600 });
      log(
        `Created ${dotEnvFile} with a generated MSSQL_SA_PASSWORD (git-ignored; delete it after \`docker compose --profile dev down -v\`).`,
      );
      saPassword = readDotEnv().MSSQL_SA_PASSWORD || null;
    }
    if (!saPassword) fail(`MSSQL_SA_PASSWORD missing in ${dotEnvFile}.`);
    log('Starting SQL Server (docker compose up -d sqlserver)...');
    if (!run('docker', ['compose', 'up', '-d', 'sqlserver']).ok)
      fail('docker compose up -d sqlserver failed.');
  } else {
    log(`SQL Server reachable on ${sqlHost}:${sqlPort}.`);
    if (!saPassword && !process.env.Database__ConnectionString) {
      fail(
        `SQL Server already runs on ${sqlHost}:${sqlPort}, but its credentials are unknown (no MSSQL_SA_PASSWORD ` +
          `in ${dotEnvFile} and no Database__ConnectionString). Export Database__ConnectionString, e.g. ` +
          `"Server=${sqlHost},${sqlPort};Database=${dbName};User Id=<user>;Password=<password>;TrustServerCertificate=True", ` +
          "or put that server's SA password into .env as MSSQL_SA_PASSWORD=..., or stop that server so this script " +
          'can start the Compose one.',
      );
    }
  }
  if (docker && sqlContainerId()) await waitForSqlHealthy();

  const connectionString =
    process.env.Database__ConnectionString ||
    (saPassword
      ? `Server=${sqlHost},${sqlPort};Database=${dbName};User Id=sa;Password=${saPassword};TrustServerCertificate=True`
      : fail(`Set Database__ConnectionString or MSSQL_SA_PASSWORD in ${dotEnvFile}.`));
  return { connectionString, saPassword };
}

/** Env vars win, then e2e/.auth/stack.env.json (so reruns against the same database keep working), then random. */
function resolveCredentials(saPassword) {
  const saved = readStackEnv();
  if (!saved && !ci && saPassword) {
    const users = countUsers(saPassword);
    if (users !== null && users > 0 && !process.env.E2E_ADMIN_PASSWORD) {
      fail(
        `The database ${dbName} already has ${users} user(s) but ${stackEnvFile} is missing, so the E2E admin ` +
          'credentials are unknown (the API seeds the admin only into an empty Users table). ' +
          'Run `npm run e2e:stack -- --fresh` to drop the dev SQL data volume (docker compose --profile dev down -v) and start over, ' +
          'or export E2E_ADMIN_EMAIL / E2E_ADMIN_PASSWORD / E2E_ADMIN_NEW_PASSWORD.',
      );
    }
  }
  const creds = {
    adminEmail: process.env.E2E_ADMIN_EMAIL || saved?.adminEmail || 'admin@e2e.test',
    adminPassword: process.env.E2E_ADMIN_PASSWORD || saved?.adminPassword || strongPassword(),
    adminNewPassword:
      process.env.E2E_ADMIN_NEW_PASSWORD || saved?.adminNewPassword || strongPassword(),
    apiUrl,
  };
  mkdirSync(authDir, { recursive: true });
  writeFileSync(stackEnvFile, `${JSON.stringify(creds, null, 2)}\n`, { mode: 0o600 });
  log(
    `E2E credentials in ${path.relative(webRoot, stackEnvFile)} (admin ${creds.adminEmail}; passwords not shown).`,
  );
  return creds;
}

function migrate(connectionString) {
  log('dotnet tool restore');
  if (!run('dotnet', ['tool', 'restore']).ok) fail('dotnet tool restore failed.');
  // `dotnet ef` reads project metadata BEFORE it builds, and that needs obj/project.assets.json: on a fresh clone (CI)
  // it fails with NETSDK1004 unless the projects were restored first. Restoring the API restores Infrastructure too.
  log('dotnet restore (API project and its references)');
  if (!run('dotnet', ['restore', 'src/EnterpriseRag.API/EnterpriseRag.API.csproj']).ok)
    fail('dotnet restore failed.');
  log('Applying migrations (dotnet ef database update, Release)...');
  const r = run(
    'dotnet',
    [
      'ef',
      'database',
      'update',
      '--configuration',
      'Release',
      '--startup-project',
      'src/EnterpriseRag.Infrastructure',
      '--project',
      'src/EnterpriseRag.Infrastructure',
    ],
    { env: { ...process.env, Database__ConnectionString: connectionString } },
  );
  if (!r.ok) fail('dotnet ef database update failed.');
}

async function apiReady() {
  try {
    const res = await fetch(`${apiUrl}/health/ready`, { signal: AbortSignal.timeout(3000) });
    return res.status === 200;
  } catch {
    return false;
  }
}

function stopTree(child) {
  if (!child || child.exitCode !== null) return;
  if (isWindows) {
    spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
  } else {
    try {
      process.kill(-child.pid, 'SIGTERM'); // the whole process group (dotnet run + the API)
    } catch {
      child.kill('SIGTERM');
    }
  }
}

let storageRoot = null;
let ownsStorageRoot = false;

async function main() {
  if (await apiReady()) {
    fail(
      `Something already answers ${apiUrl}/health/ready. Stop that API first (this script owns the E2E API process).`,
    );
  }
  const { connectionString, saPassword } = await ensureSql();
  const creds = resolveCredentials(saPassword);
  migrate(connectionString);

  const port = new URL(apiUrl).port || '80';
  // A private, per-run object store (never inside the repository); removed again in shutdown().
  storageRoot = process.env.Storage__Local__RootPath || mkdtempSync(path.join(os.tmpdir(), 'rag-e2e-documents-'));
  ownsStorageRoot = !process.env.Storage__Local__RootPath;
  log(`Document storage: ${storageRoot}${ownsStorageRoot ? ' (temporary, removed on stop)' : ''}.`);
  const apiEnv = {
    ...process.env,
    ASPNETCORE_URLS: `http://127.0.0.1:${port}`,
    ASPNETCORE_ENVIRONMENT: process.env.ASPNETCORE_ENVIRONMENT || 'Production',
    Database__ConnectionString: connectionString,
    Jwt__SigningKey: process.env.Jwt__SigningKey || randomBytes(48).toString('base64'),
    Seed__AdminEmail: creds.adminEmail,
    Seed__AdminPassword: creds.adminPassword,
    // E2E only: every browser, worker and API helper of the suite shares ONE client IP, so the production per-IP limits
    // (login 10/min, refresh 30/min) would throttle the suite itself. Raised here (local and --ci); production keeps
    // the defaults (docs/SECURITY.md). Environment values win.
    RateLimit__LoginPermitsPerMinute: process.env.RateLimit__LoginPermitsPerMinute || '1000',
    RateLimit__RefreshPermitsPerMinute: process.env.RateLimit__RefreshPermitsPerMinute || '3000',
    RateLimit__UploadPermitsPerMinute: process.env.RateLimit__UploadPermitsPerMinute || '1000',
    Storage__Provider: process.env.Storage__Provider || 'Local',
    Storage__Local__RootPath: storageRoot,
  };
  log(
    `Building and starting the API in Release on ${apiUrl} (dotnet run -c Release --no-launch-profile)...`,
  );
  const child = spawn('dotnet', ['run', '-c', 'Release', '--no-launch-profile'], {
    cwd: apiProjectDir, // content root: appsettings.json is found
    env: apiEnv,
    stdio: 'inherit',
    detached: !isWindows, // own process group on Linux so the whole tree can be stopped
  });

  let stopping = false;
  const shutdown = (code) => {
    if (stopping) return;
    stopping = true;
    log('Stopping the API...');
    stopTree(child);
    if (ownsStorageRoot && storageRoot) {
      try {
        rmSync(storageRoot, { recursive: true, force: true });
      } catch {
        // temp data only; a still-locked file (Windows) must not fail the shutdown
      }
    }
    if (down && !ci) {
      log(
        '--down: stopping the SQL container (docker compose --profile dev down; data volume kept).',
      );
      run('docker', ['compose', '--profile', 'dev', 'down']);
    }
    process.exit(code);
  };
  process.on('SIGINT', () => shutdown(0));
  process.on('SIGTERM', () => shutdown(0));
  if (isWindows) process.on('SIGBREAK', () => shutdown(0));
  child.on('exit', (code) => {
    if (!stopping) {
      console.error(`[e2e-stack] ERROR: the API exited with code ${code}.`);
      shutdown(1);
    }
  });

  const deadline = Date.now() + 120_000;
  while (!(await apiReady())) {
    if (Date.now() > deadline) {
      console.error(`[e2e-stack] ERROR: ${apiUrl}/health/ready did not answer 200 within 120 s.`);
      shutdown(1);
      return;
    }
    await delay(1000);
  }
  log(
    `API PID ${child.pid} (dotnet run). stack ready: ${apiUrl} — now run \`npm run e2e\` in another shell. Ctrl+C stops the API.`,
  );
}

main().catch((error) => fail(error instanceof Error ? error.message : String(error)));
