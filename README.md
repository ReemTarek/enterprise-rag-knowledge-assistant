# Enterprise RAG Knowledge Assistant

A self-hosted knowledge platform for organizations, built as a modular monolith on .NET 11 with an Angular client.
The long-term goal is a retrieval-augmented-generation assistant that answers questions from an organization's own
documents with source citations, using local models (Ollama) so that no data leaves the machine.

**Today the backend is a working assistant, but there is no chat screen yet.** You can sign in, manage users (admins), create and share knowledge bases with role-based access, upload documents (PDF, DOCX, TXT) and let the Worker index them, in English, German and Arabic (right-to-left). Questions are asked through the API (`POST /api/knowledge-bases/{id}/answer`, see "Manual testing"); the Angular chat UI is planned for Phase 5. Answers need a local Ollama with `bge-m3` and `qwen3:8b`; everything else runs without it, but indexing and answering do not.

## Status

| Phase | Scope | State |
|---|---|---|
| 1 | Solution skeleton, onion architecture with enforced rules, EF Core, logging, health checks, CI | Done, merged |
| 2a | Backend: identity (JWT + rotating refresh cookie), users, knowledge bases, membership, authorization, rate limiting | Done, merged |
| 2b | Angular client: sign-in, forced password change, knowledge bases and members, admin users, i18n/RTL, accessibility, full-stack Playwright E2E | Done, merged to `main` |
| Containerization | Docker images and a one-command local deployment, CI smoke test, this documentation | Done on `feature/containerization` |
| 3 | Documents: upload, storage, versions, lifecycle | In progress on `phase-3-documents` (fonts/CSP work done; not merged) |
| 4 | RAG: indexing in the Worker, retrieval, grounded answers with citations (API: `POST /api/knowledge-bases/{id}/answer`; no UI yet), golden-set evaluation, access matrix on real SQL and Qdrant | Implemented on `phase-4-rag` (evaluation measured on a 44-question smoke set; not merged) |
| 5+ | Chat UI, production hardening | Planned |

Details, commit lists and known issues: [docs/PROJECT_PROGRESS.md](docs/PROJECT_PROGRESS.md) and
[docs/IMPLEMENTATION_ROADMAP.md](docs/IMPLEMENTATION_ROADMAP.md).

## Tech stack

.NET 11 (ASP.NET Core Web API, Worker Service), EF Core with SQL Server 2022, Serilog, JWT bearer authentication;
Angular 22 (standalone, zoneless, signals) with Angular Material and Transloco; xUnit/Testcontainers on the backend,
Vitest and Playwright on the frontend; Docker Compose and nginx for deployment; GitHub Actions for CI.

## Repository layout

```text
src/
  EnterpriseRag.Domain          entities and rules, no dependencies
  EnterpriseRag.Application     use cases, abstractions
  EnterpriseRag.Infrastructure  EF Core, SQL Server, JWT, seeding, migrations
  EnterpriseRag.API             ASP.NET Core Web API (controllers, auth, health, rate limits)
  EnterpriseRag.Worker          background worker (no job loop yet)
  EnterpriseRag.Shared          shared contracts and options
tests/                          Domain, Application, Architecture, Infrastructure, API.IntegrationTests
frontend/enterprise-rag-web/    Angular client, unit tests, Playwright E2E, nginx config, Dockerfile
deploy/migrate/                 Dockerfile of the one-shot EF migration bundle
scripts/deploy-local.mjs        helper for the Docker Compose deployment
docker-compose.yml              profiles: dev (SQL Server only) and deploy (the whole stack)
.env.example                    every setting of the Compose stack (copy or generate .env; never commit it)
docs/                           architecture, API, database, security, infrastructure, frontend, ADRs, plans
```

## Prerequisites

| Tool | Version | Needed for |
|---|---|---|
| Git | any recent | cloning |
| Docker | Docker Desktop 4.x+ (Windows/macOS) or Docker Engine with the Compose v2 plugin (Linux); the stack was verified with Docker 29.9 | deployment, dev SQL Server, integration tests (Testcontainers) |
| Node.js | `^22.22.3`, `^24.15.0` or `>=26` (CI uses 24; 26.13 verified locally) | the deployment helper (`node scripts/deploy-local.mjs`, any current Node works for it), the frontend, E2E |
| .NET SDK | 11.0.100 or newer 11.0.x feature band (`global.json`, `rollForward: latestFeature`); install the latest patch, because the build treats NuGet vulnerability advisories as errors | backend development and tests (not needed to *run* the deployment: images are built in Docker) |
| Ollama | recent; `ollama pull bge-m3` and `ollama pull qwen3:8b` | indexing documents and answering questions (runs on the host, not in Compose); everything else works without it |

Commands below are written so they work in PowerShell, cmd and bash unless a variant is shown. Docker must be
**running** before any Docker command (Docker Desktop: wait for "Engine running").

## Quick start: run the whole stack with Docker Compose

Needs only Git, Docker and Node (no .NET SDK, no `npm install`).

```bash
git clone https://github.com/ReemTarek/enterprise-rag-knowledge-assistant.git
cd enterprise-rag-knowledge-assistant
node scripts/deploy-local.mjs up
```

`up` creates the git-ignored `.env` with random strong secrets (database password, JWT signing key, initial admin
password; it never overwrites a value you set and never prints a secret), builds four images, starts SQL Server, applies
the migrations, starts the API, the worker and the web UI, and waits until everything is healthy. Time: about 20
seconds when the images already exist, one to two minutes when only some layers are cached, and several minutes for the
very first build (base-image downloads).

1. Open **http://localhost:8080**.
2. Sign in as `admin@local.test` (`SEED_ADMIN_EMAIL`). The password is the value of `SEED_ADMIN_PASSWORD` in `.env`.
3. You are forced to choose a new password (12 to 128 characters with an upper-case letter, a lower-case letter and a
   digit). Afterwards the `.env` value no longer works: it only seeds an **empty** database.
4. Create a user under Admin > Users (a temporary password is shown once), then create a knowledge base and add the user
   as a member.

Day-to-day commands (from the repository root):

```bash
node scripts/deploy-local.mjs status           # containers and health
node scripts/deploy-local.mjs logs api         # recent logs: db, migrate, api, worker, web (all if no name)
node scripts/deploy-local.mjs down             # stop and remove containers, KEEP the data
node scripts/deploy-local.mjs up --no-build    # start again from the existing images
node scripts/deploy-local.mjs reset --yes      # stop and DELETE the deployment data (the database; documents too, once they exist)
node scripts/deploy-local.mjs smoke            # automated smoke test against the running stack
```

Only the web UI is published, on `127.0.0.1:8080` (this machine only). The API and the database are reachable only
inside the Compose network. Everything about the deployment (services, hardening, health checks, what is not covered):
[docs/INFRASTRUCTURE.md](docs/INFRASTRUCTURE.md#deployment-docker-compose-single-machine).

## Development setup (run the parts on your machine)

The development flow runs SQL Server in Docker and the API and the Angular dev server on the host, so that you can
debug and hot-reload. It uses the Compose profile `dev` (only SQL Server, published on `127.0.0.1:1433`) and does not
interfere with the deployment profile.

### 1. Clone and restore

```bash
git clone https://github.com/ReemTarek/enterprise-rag-knowledge-assistant.git
cd enterprise-rag-knowledge-assistant
dotnet tool restore        # dotnet-ef 11.0.0 (tool manifest in .config)
dotnet restore             # a fresh clone must restore before `dotnet ef` (otherwise error NETSDK1004)
```

### 2. Configuration for the dev stack

Create `.env` with a SQL Server SA password (8+ characters with three of upper/lower/digit/symbol, and none of
`$ ; = ' "` or spaces), either by generating everything (also fills the deployment values, harmless) or by hand:

```bash
node scripts/deploy-local.mjs env          # generates .env
# or: copy .env.example to .env and replace every CHANGE_ME value
```

Then start SQL Server and wait for `healthy`:

```bash
docker compose up -d sqlserver
docker compose ps
```

The API needs a connection string, a JWT signing key and (for an empty database) the initial admin. Environment
variables use a double underscore for `:`; you can use user-secrets instead (the API project has a `UserSecretsId`,
see [docs/INFRASTRUCTURE.md](docs/INFRASTRUCTURE.md)). Replace the three placeholders with your own values.

PowerShell:

```powershell
$env:Database__ConnectionString = "Server=127.0.0.1,1433;Database=EnterpriseRag;User Id=sa;Password=<MSSQL_SA_PASSWORD from .env>;TrustServerCertificate=True"
$env:Jwt__SigningKey = "<at least 32 random bytes, e.g. openssl rand -base64 48>"
$env:Seed__AdminEmail = "admin@local.test"
$env:Seed__AdminPassword = "<12+ chars, upper, lower, digit>"
$env:ASPNETCORE_URLS = "http://127.0.0.1:5180"
```

bash:

```bash
export Database__ConnectionString="Server=127.0.0.1,1433;Database=EnterpriseRag;User Id=sa;Password=<MSSQL_SA_PASSWORD from .env>;TrustServerCertificate=True"
export Jwt__SigningKey="<at least 32 random bytes, e.g. openssl rand -base64 48>"
export Seed__AdminEmail="admin@local.test"
export Seed__AdminPassword="<12+ chars, upper, lower, digit>"
export ASPNETCORE_URLS="http://127.0.0.1:5180"
```

### 3. Apply the migrations

```bash
dotnet ef database update --configuration Release --startup-project src/EnterpriseRag.Infrastructure --project src/EnterpriseRag.Infrastructure
```

### 4. Run the API and the worker

```bash
dotnet run -c Release --project src/EnterpriseRag.API --no-launch-profile
```

The API listens on `http://127.0.0.1:5180` (the Angular dev proxy expects this port). On the first start with an empty
migrated database it seeds the admin. Health: `http://127.0.0.1:5180/health/live` and `/health/ready` (200 only when
SQL Server answers). To get Swagger UI at `/swagger` run in the Development environment: set
`ASPNETCORE_ENVIRONMENT=Development` before starting (Swagger exists only there; it is deliberately absent in the
deployment). The Worker has no job loop yet; start it with `dotnet run -c Release --project src/EnterpriseRag.Worker`
if you want to see it boot.

### 5. Run the Angular client

```bash
cd frontend/enterprise-rag-web
npm ci
npm start
```

Open **http://localhost:4200**. The dev server proxies `/api` and `/health` to `127.0.0.1:5180` (`proxy.conf.json`), so
browser and API share one origin: there is no CORS, and the `SameSite=Strict` refresh cookie works. Sign in with the
seed admin; the language switcher offers English, Deutsch and Arabic (RTL).

### Stopping and resetting

`Ctrl+C` stops the API and the dev server. `docker compose --profile dev down` stops SQL Server and keeps the data;
`docker compose --profile dev down -v` deletes the dev database. Neither touches the deployment profile.

## Manual testing

After `up` (http://localhost:8080) or the dev setup (http://localhost:4200):

1. Sign in as the seeded admin. A wrong password shows an error.
2. You are redirected to the forced password change; typing `/knowledge-bases` or `/admin` in the address bar returns
   you to it; a weak password is rejected; a strong one lands on knowledge bases; reloading keeps you signed in.
3. Knowledge bases: create (Escape/Cancel work), open, edit name and description, list paging.
4. Members: add a user (type 2+ characters), change a role (Owner/Editor/Viewer), remove a member; the last owner
   cannot be removed. Sign in as that user in a private window and confirm what each role may and may not do; a
   non-member gets "not found".
5. Admin > Users: create a user (the temporary password dialog shows it once and cannot be dismissed with Escape),
   reset a password, deactivate a user. Sign in as the new user: you must change the temporary password first.
6. Language: switch English, German, Arabic. No raw keys appear; in Arabic the page is mirrored (`dir="rtl"`) and the
   choice survives a reload.
7. Keyboard only: logical Tab order, visible focus, dialogs trap and return focus.
8. Unknown route shows the not-found page; opening an admin page as a normal user shows the forbidden page.
9. Browser devtools: no token or password in storage; the `refresh_token` cookie is HttpOnly, Secure, SameSite=Strict
   with path `/api/auth`; no console errors.

The long checklist with expected results is in [docs/FRONTEND.md](docs/FRONTEND.md) ("User manual checklist").

API exploration (with the dev stack, replace the password; `jq` is optional):

```bash
curl -s -X POST http://127.0.0.1:5180/api/auth/login -H "Content-Type: application/json" \
  -d '{"email":"admin@local.test","password":"<password>"}'
# The response contains accessToken and mustChangePassword. While mustChangePassword is true, change the password first:
curl -s -X POST http://127.0.0.1:5180/api/auth/password -H "Authorization: Bearer <accessToken>" \
  -H "Content-Type: application/json" -d '{"currentPassword":"<old>","newPassword":"<new>"}'
# then sign in again and use the new token:
curl -s http://127.0.0.1:5180/api/me -H "Authorization: Bearer <accessToken>"
```

### Asking a question (API only: there is no UI for it yet)

Answers come from documents that the Worker has finished indexing, so Ollama must be running on the host with both models pulled
(`ollama pull bge-m3` and `ollama pull qwen3:8b`) and a document must be `Indexed` (check its `status` in
`GET /api/knowledge-bases/{id}/documents`). Without Ollama everything else keeps working: documents stay `Uploaded` and a question gets a
503 problem (`code: embedding_unavailable`). An admin can call `GET /api/admin/dependencies` to see whether Ollama (with both models) and Qdrant are reachable (the deployed proxy forwards only `/api/`, `/health/live` and `/health/ready`; the anonymous `/health/dependencies` was removed).

```bash
# <token> is the accessToken of a user who is a member of the knowledge base (Viewer is enough); <kb> is its id.
curl -s -X POST http://127.0.0.1:5180/api/knowledge-bases/<kb>/answer \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"question":"How many vacation days do employees have?"}'
# {"answer":"... [1].","language":"en","insufficientInformation":false,
#  "citations":[{"marker":1,"documentId":"...","documentTitle":"Leave policy","versionId":"...","versionNumber":1,
#                "pageStart":null,"pageEnd":null,"heading":null,"chunkId":"...","score":0.7}]}
# Through the Compose deployment use http://127.0.0.1:8080 (the web proxy) instead of :5180 for every /api/ call, including this one.
curl -s http://127.0.0.1:5180/api/admin/dependencies -H "Authorization: Bearer <adminToken>"
# {"status":"Healthy","totalDurationMs":12,"checks":[{"name":"ollama","status":"Healthy","code":"ok"},{"name":"qdrant","status":"Healthy","code":"ok"}]}
```

Limits, stated plainly: at most 10 questions per user per minute (429 with `Retry-After`), questions up to 2000 characters, an answer is
capped at 700 tokens, and "insufficient information" (HTTP 200, `insufficientInformation: true`) is a normal outcome. Quality was measured once, on a 44-question synthetic smoke set (hit@5 0.97 with `bge-m3`, on single-chunk documents (each of the 12 documents is one chunk at 700/100; the 150/25 stress run is the more telling one); the model's reply carried a valid citation marker in 34 of 35 replies, two of those being cited non-answers: Arabic unanswerable questions that got a "no information" reply with a `[1]`): see [docs/evaluation/2026-12-phase4-results.md](docs/evaluation/2026-12-phase4-results.md). It is not a benchmark of your documents.

Endpoint reference: [docs/API_DESIGN.md](docs/API_DESIGN.md) (or Swagger in Development).

## Automated tests

| Suite | Command (from repo root unless noted) | Covers | Needs | Time (measured, warm caches) |
|---|---|---|---|---|
| Backend unit: Domain, Application, Architecture | `dotnet test tests/EnterpriseRag.Domain.Tests -c Release` (same for `Application.Tests`, `Architecture.Tests`) | entity rules, use cases with fakes, onion-architecture rules (layer references, sealed handlers, controllers exist) | .NET SDK | seconds |
| Backend integration: Infrastructure, API | `dotnet test tests/EnterpriseRag.Infrastructure.Tests -c Release` and `dotnet test tests/EnterpriseRag.API.IntegrationTests -c Release` | EF Core against a real SQL Server (Testcontainers), full HTTP pipeline, auth, authorization matrix, rate limits, forwarded headers | .NET SDK and **running Docker** | about 1.5 min |
| All backend | `dotnet test -c Release` | the above | Docker | about 70 s (warm build) |
| Frontend unit and lint | in `frontend/enterprise-rag-web`: `npm run test:ci`; `npm run lint` | Vitest component, guard and store tests; ESLint, unsafe-API guard, i18n key parity, E2E type check, deployment helper tests | Node, `npm ci` | about 20 s |
| Frontend build | `npm run build` then `npm run check:build-csp` | production build; fails if the output needs inline scripts or third-party origins | Node | under 10 s (warm cache) |
| End-to-end (Playwright) | in `frontend/enterprise-rag-web`: shell 1 `npm run e2e:stack`, shell 2 `npm run e2e` | real browser against SQL Server + API + Angular dev server: auth, session, KBs, members, documents (upload, download, versions, rejections, roles, drag and drop, RTL, axe), admin, i18n/RTL, accessibility, CSP; 89 tests in 3 projects | Docker, .NET, `npm ci`, once `npx playwright install chromium` | about 2 min plus stack start |
| Deployed smoke | `node scripts/deploy-local.mjs up` then `node scripts/deploy-local.mjs smoke` | the containerized stack through nginx with production settings and strict CSP | Docker, Node, `npm ci` in the frontend, Chromium | about 6 s plus `up` |
| Nginx proxy config | in `frontend/enterprise-rag-web`: `npm run test:nginx` (also part of `npm run lint`) | the `/api/` proxy timeout exceeds the API worst case (queue + embedding + chat) | Node | seconds |
| RAG evaluation (opt-in) | `RAG_EVAL=1 dotnet test tests/EnterpriseRag.Infrastructure.Tests -c Release --filter "Category=Evaluation"` | golden set of 44 questions through the real pipeline (real SQL Server, Qdrant, Ollama); skipped without `RAG_EVAL=1` or Ollama; never run in CI | Docker, Ollama with `bge-m3`, `nomic-embed-text`, `qwen3:8b` | several minutes |

Useful variants:

```bash
dotnet test tests/EnterpriseRag.API.IntegrationTests -c Release --filter "FullyQualifiedName~Login"   # a subset
npm run e2e -- e2e/smoke.spec.ts          # one E2E file            (in frontend/enterprise-rag-web)
npm run e2e -- -g "AdminStorageState"     # one E2E test by title
npm run e2e -- --ui                       # Playwright UI mode; or --debug; reports: npm run e2e:report
npm run e2e:stack -- --fresh              # drop the dev database volume and start with new credentials (needs .env)
```

E2E projects: `chromium` (desktop), `chromium-mobile` and `chromium-prod` (production build with the strict CSP).
Details, environment variables and the E2E strategy: [docs/FRONTEND.md](docs/FRONTEND.md) ("E2E tests"). The deployed
smoke test changes the seeded admin password once per stack lifetime and is documented there too.

### What CI runs

[`.github/workflows/ci.yml`](.github/workflows/ci.yml), on every push and pull request:

| Job | What it does |
|---|---|
| `build-test` | `dotnet restore`, `dotnet build -c Release`, `dotnet test -c Release` (all backend suites, Testcontainers, `-m:1`: one test project at a time; SQL Server and Qdrant images pre-pulled) |
| `frontend` | `npm ci`, `npm run lint`, `npm run test:ci`, `npm run build`, `npm run check:build-csp` (Node 24) |
| `e2e` | SQL Server service container, migrations, API in Release, Playwright suite; needs `build-test` and `frontend` |
| `container-smoke` | generates `.env`, builds the images, starts the Compose stack, runs the deployed smoke test, checks that no secret appears in the container logs, then resets; needs `build-test` and `frontend` |

To reproduce CI locally, run the commands in the table above in the same order; for a Linux-faithful run use a clean
clone (`git clone` into a new folder) so that no local `bin/`, `obj/` or `node_modules` leak in.

## Configuration reference

The API reads configuration from `appsettings.json`, environment variables (`Section__Key`), user-secrets
(Development only) and nothing else; there are no secrets in the repository. Defaults come from the code or
`appsettings.json`.

| Setting (env var) | Required | Default | Notes |
|---|---|---|---|
| `Database__ConnectionString` | yes | none | SQL Server connection string; the Compose deployment builds it from `MSSQL_SA_PASSWORD` |
| `Jwt__SigningKey` | yes | none, startup fails | HMAC-SHA256 key, at least 32 bytes; startup also refuses values containing `CHANGE_ME` |
| `Jwt__Issuer`, `Jwt__Audience` | yes | `EnterpriseRag` | must be the same for issuing and validating |
| `Jwt__AccessTokenMinutes`, `Jwt__RefreshTokenDays` | no | 15, 7 | 1 to 1440, 1 to 365 |
| `Seed__AdminEmail`, `Seed__AdminPassword` | only while no users exist | none | initial admin; must change the password at first sign-in |
| `Security__MaxFailedLogins`, `Security__LockoutMinutes`, `Security__MinPasswordLength` | no | 5, 15, 12 | lockout and password policy |
| `RateLimit__LoginPermitsPerMinute`, `RateLimit__RefreshPermitsPerMinute` | no | 10, 30 | per client IP; keep the defaults outside tests |
| `ForwardedHeaders__Enabled`, `ForwardedHeaders__KnownNetworks__N` | no | disabled | trust `X-Forwarded-For` from the listed proxy networks; Compose enables it for nginx |
| `ASPNETCORE_ENVIRONMENT`, `ASPNETCORE_URLS` | no | Production | Swagger only in Development |
| `Ai__Ollama__*`, `Rag__*` | no | in `appsettings.json` | Ollama URL, models, timeouts, queue; chunking, `Rag__ScoreThreshold` (0.45; 0.50 evaluated as a stricter option, re-tune per corpus), context budget. Reference: [AI_PROVIDER.md](docs/AI_PROVIDER.md), [RAG_PIPELINE.md](docs/RAG_PIPELINE.md) |

Compose variables (`.env`, template [`.env.example`](.env.example)):

| Variable | Default | Meaning |
|---|---|---|
| `MSSQL_SA_PASSWORD` | generated | SQL Server `sa` password (dev and deploy); fixed when the data volume is created |
| `JWT_SIGNING_KEY`, `JWT_ISSUER`, `JWT_AUDIENCE` | generated key, `EnterpriseRag` | passed to the API |
| `SEED_ADMIN_EMAIL`, `SEED_ADMIN_PASSWORD` | `admin@local.test`, generated | initial admin (empty database only) |
| `BIND_ADDRESS`, `WEB_PORT` | `127.0.0.1`, `8080` | where the web UI is published; `0.0.0.0` exposes plain HTTP to your network |
| `API_UPSTREAM` | `http://api:8080` | nginx proxy target |
| `APP_VERSION`, `GIT_REVISION` | `0.0.0-local`, current commit | image labels |

Ports: web `127.0.0.1:8080` (deploy), SQL Server `127.0.0.1:1433` (dev profile only), API `127.0.0.1:5180` and Angular
`4200` (development on the host). Full list of variables and validation rules:
[docs/INFRASTRUCTURE.md](docs/INFRASTRUCTURE.md).

### Data, backup, restore, upgrades, logs

- Data lives in named volumes: `enterprise-rag_db-data` (deployment database) and `enterprise-rag_sqlserver-data` (dev).
  `down` keeps them, `reset --yes` / `down -v` deletes them. There is no automated backup.
- Manual backup of the deployed database (the file is written inside the volume, then copied out). Run it from the
  repository root. The SA password is read inside the container, so it never appears on your command line. Bash:

  ```bash
  docker compose --profile deploy exec db bash -c '/opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -Q "BACKUP DATABASE EnterpriseRag TO DISK = N'"'"'/var/opt/mssql/data/EnterpriseRag.bak'"'"' WITH INIT"'
  docker compose --profile deploy cp db:/var/opt/mssql/data/EnterpriseRag.bak ./EnterpriseRag.bak
  ```

  PowerShell (Windows PowerShell 5.1 quoting; the `\"` is intentional):

  ```powershell
  docker compose --profile deploy exec db bash -c '/opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P $MSSQL_SA_PASSWORD -Q \"BACKUP DATABASE EnterpriseRag TO DISK = N''/var/opt/mssql/data/EnterpriseRag.bak'' WITH INIT\"'
  docker compose --profile deploy cp db:/var/opt/mssql/data/EnterpriseRag.bak ./EnterpriseRag.bak
  ```

  `*.bak` is git-ignored. Restore on the same stack (bash shown; in PowerShell use the same `bash -c` quoting as above with
  `RESTORE DATABASE EnterpriseRag FROM DISK = N''...'' WITH REPLACE`): stop the clients, restore, start them again:

  ```bash
  docker compose --profile deploy stop web api worker
  docker compose --profile deploy exec db bash -c '/opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -Q "RESTORE DATABASE EnterpriseRag FROM DISK = N'"'"'/var/opt/mssql/data/EnterpriseRag.bak'"'"' WITH REPLACE"'
  docker compose --profile deploy start api worker web
  ```

  The backup contains password hashes and personal data: store it like a secret.
- Upgrading: pull the new code, then `node scripts/deploy-local.mjs up` rebuilds the images; the one-shot `migrate`
  service applies new migrations before the API starts. Add a migration with
  `dotnet ef migrations add <Name> --startup-project src/EnterpriseRag.Infrastructure --project src/EnterpriseRag.Infrastructure`.
- Logs: `node scripts/deploy-local.mjs logs [service]` (structured Serilog output, with a correlation id per request).
  Health: `/health/live` (process) and `/health/ready` (database reachable) on the API, also proxied by nginx on 8080.

## Security notes

Enforced today: passwords hashed, account lockout, rotating refresh tokens in an `HttpOnly; Secure; SameSite=Strict`
cookie with reuse detection, access token kept in memory only, server-enforced forced password change, role-based
access that answers "not found" to non-members, per-IP rate limits on sign-in and refresh, a strict CSP (inline styles only) and security
headers from nginx, no CORS, non-root read-only containers with dropped capabilities, only the web port published on
loopback, no secret in the repository, images or container logs (CI checks the logs).

Not covered yet: **TLS** (the stack speaks plain HTTP on loopback; put a TLS-terminating reverse proxy in front before
exposing it, and read the client-IP note in the infrastructure document), automated backups, high availability,
secret managers (secrets are environment variables, readable by anyone with Docker access), and everything about
documents and AI because they do not exist yet.

Dependencies: NuGet vulnerability advisories fail the build (warnings as errors), CI installs from lockfiles
(`npm ci`), and `npm audit --omit=dev --audit-level=high` should be clean. To bump a dependency, change it in
`Directory.Packages.props` or `package.json`, rebuild, run all suites, and record advisories fixed. There is no formal
disclosure process yet; please contact the author directly rather than opening a public issue. Details: [docs/SECURITY.md](docs/SECURITY.md).

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `failed to connect to the docker API` / "Docker is not running" | Start Docker Desktop and wait for "Engine running"; the helper and Testcontainers need it. |
| `port is already allocated` / address in use on 8080 or 1433 | Another program uses the port. Stop it, or set `WEB_PORT` in `.env` for the web UI. For 1433 stop the other SQL Server or the dev container (`docker compose --profile dev down`). |
| SQL Server needs a long time to become healthy | The first start takes 20 to 60 seconds; `docker compose ps` shows `starting`. If it restarts in a loop, the SA password is too weak or contains `$ ; ' "`: run `node scripts/deploy-local.mjs env`, then `reset --yes` (the old volume keeps the old password). |
| `up` says a secret is a placeholder | You copied `.env.example`. Run `node scripts/deploy-local.mjs env` to replace the `CHANGE_ME` values. |
| Sign-in with the `.env` admin password fails after the first sign-in | By design: the password was changed. Forgotten and no other admin: `node scripts/deploy-local.mjs reset --yes` (deletes all data). |
| `429 Too Many Requests` on sign-in | The login limit is 10 per minute per IP (refresh 30). Wait a minute. The E2E stack raises both limits only for its own API. |
| `dotnet ef` fails with `NETSDK1004` (assets file not found) | A fresh clone must `dotnet restore` first (and `dotnet tool restore` for `dotnet ef`). |
| Build fails with a NuGet vulnerability (`NU1902`, `NU1903`, `NU1904`) | An advisory was published for a package. Update the version in `Directory.Packages.props` (see Security notes); do not disable the audit. |
| Frontend commands complain about the Node version | `package.json` requires Node `^22.22.3`, `^24.15.0` or `>=26`. `node --test` needs a glob or file path, not a bare directory, on Node 22+ (the npm scripts already do). |
| `npm run e2e` reuses an old dev server | Playwright reuses a running server on port 4200 locally. Stop the stale `npm start`. |
| `npm run e2e:stack -- --fresh` stops with a missing `.env` | `--fresh` recreates the dev SQL volume and needs the SA password: create `.env` first (`node scripts/deploy-local.mjs env`). |
| API in a container exits with code 139 and no log | Started without configuration (no connection string or JWT key). Observed in CI and on Docker Desktop for a config-less start; use `up`, which supplies the settings. |
| Windows: "LF will be replaced by CRLF" warnings | Harmless Git line-ending notices. Scripts are Node, so line endings do not break them. |
| Windows: a program is blocked, error `0x800711C7`, or `dotnet`/Playwright binaries are refused | **Smart App Control** blocks unsigned binaries. Prefer running the tests in Docker/WSL. Turning it off (Windows Security > App & browser control > Smart App Control) lowers protection, and on some Windows builds it cannot be switched back on without reinstalling Windows. |
| `reset --yes` and `down -v` seem to lose data | They delete the deployment volumes by design. Back up first (above). |

## Contributing

Conventions used so far in this repository (not formal rules; the maintainer may change them):

- Work on a feature branch (`feature/...`, `phase-N-...`); `main` is changed after review. Plans and specs live
  under `docs/superpowers/`; architecture decisions under `docs/ARCHITECTURE_DECISIONS/`.
- Commit messages follow `type(scope): summary` (`feat`, `fix`, `docs`, `ci`, `test`, `chore`) and, for work done with
  Claude Code, end with the trailer `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`.
- Before pushing: `dotnet build -c Release`, `dotnet test -c Release`, and in the frontend `npm run lint`,
  `npm run test:ci`, `npm run build`. CI runs the same.
- New EF migration: command above, review the generated SQL, commit the migration with its tests.
- New UI language: add `src/assets/i18n/<code>.json` with every key of `en.json` (`npm run i18n:check` enforces parity)
  and add it to `SUPPORTED_LANGUAGES` in `src/app/core/i18n/language.service.ts`; see [docs/FRONTEND.md](docs/FRONTEND.md) "i18n and RTL".

## Documentation map

[Architecture](docs/ARCHITECTURE.md) | [Domain model](docs/DOMAIN_MODEL.md) | [Database](docs/DATABASE_DESIGN.md) |
[API](docs/API_DESIGN.md) | [Security](docs/SECURITY.md) | [Infrastructure and deployment](docs/INFRASTRUCTURE.md) |
[Frontend and E2E](docs/FRONTEND.md) | [Roadmap](docs/IMPLEMENTATION_ROADMAP.md) | [Progress](docs/PROJECT_PROGRESS.md) |
[RAG pipeline](docs/RAG_PIPELINE.md) | [AI provider](docs/AI_PROVIDER.md) | [Evaluation results](docs/evaluation/2026-12-phase4-results.md) | [ADRs](docs/ARCHITECTURE_DECISIONS/) | [Third-party notices](docs/THIRD_PARTY.md)

## License

There is no license file yet; ask the author before reusing the code. Third-party components and their licences: [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).
