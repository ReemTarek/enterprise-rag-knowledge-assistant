# Infrastructure

Start with the root [README](../README.md) (quick start, development setup, tests, troubleshooting); this document is the
reference for Compose, configuration and deployment. Decision record: ADR 0006.

## Local environment (Docker Compose)

`docker-compose.yml` has two profiles that never share containers, networks or volumes: **`dev`** = the services
`sqlserver` (SQL Server 2022, pinned tag `2022-CU14-ubuntu-22.04`) published on `127.0.0.1:1433` and `qdrant` (vector
database, see "Qdrant") published on `127.0.0.1:6333`, both for the API/E2E running on the host, and **`deploy`** = the whole application (see "Deployment" below). Naming `sqlserver` on the
command line activates its profile, so the dev command is unchanged; a profile-less `docker compose down` touches
nothing, use `--profile dev`.

Setup:

```bash
cp .env.example .env        # then edit MSSQL_SA_PASSWORD (strong password required)
docker compose up -d sqlserver
docker compose ps           # wait for STATUS "healthy"
```

`.env` is git-ignored; only `.env.example` (placeholder value) is committed.

- Port: `127.0.0.1:1433` only (loopback; not exposed to the network).
- Volume: named volume `sqlserver-data` mounted at `/var/opt/mssql`. `docker compose --profile dev down`
  keeps it; `docker compose --profile dev down -v` deletes the dev data (the deploy volumes are not touched).
- Healthcheck: `sqlcmd` (`/opt/mssql-tools18`, `-C` trusts the dev certificate) runs `SELECT 1`.

### Connection string

The API and the EF design-time factory read `Database:ConnectionString`
(env var `Database__ConnectionString`). Use user-secrets for the API (the API project has a `UserSecretsId`):

```bash
dotnet user-secrets set "Database:ConnectionString" "Server=127.0.0.1,1433;Database=EnterpriseRag;User Id=sa;Password=<your .env password>;TrustServerCertificate=True" --project src/EnterpriseRag.API
```

Apply migrations:

```bash
export Database__ConnectionString="Server=127.0.0.1,1433;Database=EnterpriseRag;User Id=sa;Password=<pw>;TrustServerCertificate=True"
dotnet ef database update --configuration Release --startup-project src/EnterpriseRag.Infrastructure --project src/EnterpriseRag.Infrastructure
```

### Application configuration (Phase 2a)

All keys can be set as environment variables (double underscore for `:`), user-secrets (API project) or appsettings.
Secrets must never be committed.

| Key / env var | Required | Default | Notes |
|---|---|---|---|
| `Database__ConnectionString` | yes | - | see above |
| `Jwt__Issuer`, `Jwt__Audience` | yes | `EnterpriseRag` (appsettings.json) | must match for issuing and validating |
| `Jwt__SigningKey` | yes | none (startup fails) | HMAC-SHA256 secret, at least 32 UTF-8 bytes |
| `Jwt__AccessTokenMinutes` | no | 15 | 1-1440 |
| `Jwt__RefreshTokenDays` | no | 7 | 1-365 |
| `Seed__AdminEmail`, `Seed__AdminPassword` | only while the DB has no users | - | password `Security__MinPasswordLength` to 128 chars; the seeded admin must change it at first sign-in (enforced: every other endpoint answers 403 password-change-required until then). Startup fails if the database is reachable, has a Users table (even with a later migration pending) with no live users, and these are missing or invalid. A missing Users table (SQL error 207/208) or an unreachable database only logs a warning. |
| `Security__MaxFailedLogins` | no | 5 | lockout threshold (1-100) |
| `Security__LockoutMinutes` | no | 15 | 1-1440 |
| `Security__MinPasswordLength` | no | 12 | 8-128 |
| `RateLimit__LoginPermitsPerMinute` | no | 10 | per client IP, fixed 1-minute window, login + password change (1-100000). **Keep the default in production**; only the E2E stack raises it (1000), because the whole suite shares one IP |
| `RateLimit__RefreshPermitsPerMinute` | no | 30 | same for refresh + logout (1-100000); E2E stack: 3000 |

Generate a signing key (cryptographically random, works on Windows PowerShell 5.1 and later):

```powershell
$b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
```

or, where OpenSSL is available: `openssl rand -base64 48`.

User-secrets for local development (stored outside the repo):

```bash
dotnet user-secrets set "Jwt:SigningKey" "<generated key>" --project src/EnterpriseRag.API
dotnet user-secrets set "Seed:AdminEmail" "admin@example.test" --project src/EnterpriseRag.API
dotnet user-secrets set "Seed:AdminPassword" "<strong password>" --project src/EnterpriseRag.API
```

### Document storage (Phase 3)

| Key / env var | Required | Default | Notes |
|---|---|---|---|
| `Storage__Provider` | no | `Local` | `Local` or `S3` (case-insensitive); anything else fails startup |
| `Storage__MaxFileSizeBytes` | no | 26214400 (25 MiB) | enforced on the bytes actually streamed, never on Content-Length (1 to 1 GiB) |
| `Storage__Local__RootPath` | when `Local` | none | a directory outside the web root and never served directly; Compose uses `/var/lib/enterprise-rag/documents` (volume `documents-data`); `appsettings.Development.json` uses the relative path `../../.data/documents`, which resolves against the working directory of `dotnet run` (`src/EnterpriseRag.API`) to the git-ignored `.data/documents` under the repo root (set an absolute path if you start the API from elsewhere); the API and the Worker fail fast without it; the E2E stack script uses a temp directory per run |
| `RateLimit__UploadPermitsPerMinute` | no | 20 | document uploads and replacements per user per minute (the E2E stack raises it) |
| `RateLimit__WindowSeconds` | no | 60 | length of the fixed window (1-3600) of ALL four rate-limit policies (login, refresh, upload, answer); other values change what "per minute" means. Keep 60 in production |
| `Storage__S3__BucketName`, `Storage__S3__Region` | when `S3` | none | |
| `Storage__S3__ServiceUrl`, `Storage__S3__ForcePathStyle` | no | none, `false` | S3-compatible endpoint (e.g. a self-hosted store); absolute http(s) URL |
| `Storage__PurgeGraceMinutes` | no | 60 | soft-deleted documents and abandoned uploads older than this are purged |
| `Storage__PurgeIntervalMinutes` | no | 10 | purge loop period in the Worker |
| `Storage__TempSweepAgeMinutes` | no | 60 | the Worker deletes `rag-*.tmp` spool files in the temp directory (and `*.tmp` under the Local root) whose last write is older than this (5 to 10080) |

Objects are keyed `kb/{kbId}/{documentId}/{versionId}` (GUIDs only). Both adapters accept only `A-Z a-z 0-9 _ - /` between
non-empty segments (no dots, backslashes, colons, percent signs, Windows device names, more than 512 chars), so traversal
is impossible by construction; the local adapter also checks the resolved path stays under the root.

- **Local**: streams to a temporary sibling file, flushes to disk, then renames over the target (atomic; a failed or
  cancelled write publishes nothing). The root must be writable only by the service account (the images create it with
  mode 0750 for uid 1654). A crash can leave a `*.tmp` file next to an object; they are harmless and not yet swept.
- **S3**: AWS SDK (`AWSSDK.S3`) through `TransferUtility` (single PUT, or multipart for large or unknown-length streams;
  failed multipart uploads are aborted), always with SSE-S3 (`AES256`) and no ACL (objects are private by default; **enable
  Block Public Access and ACL-disabled ownership on the bucket**, that is deployment config). SDK retry defaults apply
  (3 attempts) with a 2 minute request timeout; integrity checksums are `WHEN_REQUIRED` for S3-compatible endpoints. No
  credentials are ever configured here: the SDK default chain is used (`AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY`, a shared
  profile, or an instance/task role). Nothing in this repository, CI or the tests creates or needs a cloud resource: the
  S3 adapter is tested against an in-process stub of the S3 API; an optional smoke test (`Category=S3`) runs against a real
  S3-compatible endpoint only when `S3_TEST_SERVICE_URL` (and `S3_TEST_BUCKET`, credentials) are set, otherwise it is
  reported as skipped. It has not been run against real S3 in this phase.
- **Worker**: registers persistence, storage, `DocumentPurgeService` and the indexing pipeline (`IngestionService`, Ollama embeddings, Qdrant); no Jwt/Seed options.
  It needs `Database__ConnectionString` and the same `Storage__*` settings as the API (Compose sets both). Every
  `PurgeIntervalMinutes` (and once at start) it fails Pending/Uploading versions older than the grace period, deletes their
  objects, then deletes the objects and rows of documents soft-deleted longer than the grace period, then sweeps leftover
  spool files (`SpoolFileSweeper`). It logs counts only. The sweep also runs when the purge fails. Under Compose the API and
  the Worker have separate `/tmp` tmpfs mounts, so the temp-directory sweep does not see the API's crashed spools (tmpfs is
  wiped on restart); only the Local-root `*.tmp` sweep on the shared volume is effective there.
  The Worker has no HTTP endpoint; it touches a heartbeat file (`Ingestion__HeartbeatPath`, default `/tmp/worker-heartbeat`) every 30 s and the Compose health check requires it to be younger than 2 minutes.
  Indexing: `IngestionService` claims one Uploaded (or retryable Failed) version at a time through `SqlIngestionQueue` (the claim increments `ProcessingAttempts` and is saved BEFORE parsing, so a poison document ends Failed after `MaxAttempts`), runs `IndexDocumentVersionHandler`, retries transient failures with exponential backoff (`RetryBackoffSeconds` x 2^(attempt-1)), and once a minute requeues versions stuck in Processing past the stale timeout. Settings: `Ingestion__BatchSize` (embedding batch, 1-256, default 32), `PollIntervalSeconds`, `MaxAttempts`, `RetryBackoffSeconds`, `HeartbeatPath`; plus `Ai__Ollama__*`, `Qdrant__*`. It pauses (claims nothing, one warning per minute with the code only) while the active index configuration is missing or mismatched.
  Indexing operations notes (Phase 4):
  - **Heartbeat scope.** The heartbeat is touched by an independent 30 s timer plus once per loop pass. It proves that the process is running and the thread pool is alive; it does NOT prove that the indexing loop makes progress (a loop wedged on a stuck call keeps the timer ticking). Progress is guarded by the stale sweep instead: a version without proof of life for `ClaimTimeoutMinutes` is failed as `worker_lost` and retried or finished.
  - **Timeout rule.** `Ingestion__ClaimTimeoutMinutes` x 60 must exceed `ExtractionTimeoutSeconds` + 3 x `Ai__Ollama__TimeoutSeconds` (extraction plus one embedding batch with the client's 3 attempts); the Worker refuses to start otherwise (`IngestionTimingValidator`; defaults 900 s > 660 s).
  - **Shared Ollama.** Embedding during indexing and chat answers use the same Ollama host and GPU. A large upload can slow answers while it is being indexed, and the reverse; there is only a chat concurrency limit, no priority between the two. Keep large imports for quiet hours on small machines.
  - **Memory.** Extracted text is not streamed: the whole text (up to `Ingestion__MaxExtractedBytes`, 50 MiB of characters) plus the chunks and their vectors of one document are held in memory, so the worst case for one job is several hundred MiB (hence `mem_limit: 1g`). Jobs run one at a time.
  - **What is verified where.** Indexing is verified by unit and integration tests with fake embeddings, an in-memory vector store and a fake store contract run against both the in-memory and the Qdrant adapter where Qdrant is available. There is no Ollama in CI, and the container smoke test only proves that the Worker starts and its heartbeat goes healthy; real embedding quality is measured only by the opt-in golden-set evaluation (`RAG_EVAL=1`, see RAG_PIPELINE.md) on a machine with Ollama; the deployed stack was additionally exercised end to end once by hand on 2026-12-29 (upload, Worker indexing with real Ollama, cited answer through the proxy, delete, admin dependency route; see PROJECT_PROGRESS.md).
  - **Arabic PDF hint.** `arabic_pdf_low_quality` is a hint stored as `WarningCode` on an indexed version: text extracted from the PDF looks like it lost letter dots (visual-order or font-mapped Arabic). It never blocks indexing and must not be turned into a failure.
  - **Reconcile pass.** After a stale sweep and every `Ingestion__ReconcileIntervalMinutes` (default 10) the Worker repairs leftovers of crashes and outages (`ReconcileVectorsHandler`): vectors of terminally failed versions (including a final `worker_lost`), of versions superseded by a newer indexed version, of deleting versions and of soft-deleted documents are deleted, active vectors of versions waiting for a retry are switched off, and the collection of every Retired index configuration that still exists is deleted again (its delete after retiring may have failed; no time window). The document part only looks at documents with activity or a deletion in the last `Ingestion__OrphanWindowHours` (default 72). It never changes SQL state, never burns an attempt, and an outage just means "again at the next pass". Retrieval does not depend on it for correctness (`RetrievalService` re-validates every hit against SQL; see `docs/SECURITY.md` "Retrieval and answers"); it keeps the index small and the TopK window clean.
  - **Index rebuild.** If `Ai__Ollama__EmbeddingModel` or `EmbeddingDimensions` differ from the Active index configuration, or the Active collection has vanished from Qdrant while documents are indexed (volume reset), the loop re-embeds every indexed document (from the stored files) into a new collection and switches over after validation (`RebuildIndexHandler`). Until then it claims nothing and answers are refused as an index mismatch (`warning` log with a code once a minute). A source that can never be rebuilt (file gone or unreadable, no text) is flagged `Failed` with its code, audited as `index.rebuild_source_skipped` and skipped so it cannot block the rest; only transient failures (Ollama, Qdrant or the database unavailable) pause the rebuild. Re-embedding needs Ollama and the stored files; progress is kept in the Building configuration, so a restart resumes instead of starting over. Set the dimension that belongs to the model; the old collection is deleted after the switch (a failed delete is retried by the reconcile pass).
  - **Leftover Building configuration (known limit).** If a rebuild after a LOST collection fails part-way and the original collection then reappears (for example a restored Qdrant volume), the unfinished Building configuration for the same model is still continued, so documents are re-embedded although the original index would have worked again. It costs time, not correctness; deleting the Building row by hand (or waiting for it to finish) resolves it.
  - **Host registrations.** The API host registers only the API-safe Application handlers (`AddApplication`); the indexing, rebuild, reconcile and purge handlers (`AddIndexing`) are registered by the Worker host only, and `AddAnswering` (retrieval and the answer use case) plus the AI and vector store adapters by the API host when it serves answers. A Development start validates the container (scopes and build): `HostStartupValidationTests` fails if the API registers something it cannot build.

### Quick start (local run)

1. `cp .env.example .env`, set a strong `MSSQL_SA_PASSWORD`, then `docker compose up -d sqlserver` and wait for `healthy`.
2. Set `Database:ConnectionString` (user-secrets or env var, above) and apply migrations with the `dotnet ef` command above.
3. Set `Jwt__SigningKey`, `Seed__AdminEmail`, `Seed__AdminPassword` (user-secrets or env vars).
4. `dotnet run --project src/EnterpriseRag.API -c Release` (or `--launch-profile` in Development for Swagger). On the first start with an empty,
   migrated database the admin is seeded. If the Users table does not exist yet or the database is unreachable, the seed is skipped
   with a warning. Sign in as the seeded admin and call `POST /api/auth/password` first: until then every other
   authenticated endpoint except `GET /api/me` returns 403 `password-change-required`.
5. `curl -X POST http://localhost:<port>/api/auth/login -H "Content-Type: application/json" -d '{"email":"...","password":"..."}'`.
   The refresh cookie is `Secure`, so plain-http clients such as curl do not resend it automatically.

### Browser clients: HTTPS and CORS

- The refresh cookie is `Secure; SameSite=Strict; Path=/api/auth`. Browsers store and send `Secure` cookies only over
  HTTPS, with `http://localhost` as the usual exception, so serve the API over HTTPS (or localhost) for browser sign-in
  to keep a session.
- **No CORS is configured.** A browser app on another origin cannot call the API (and cross-site requests would not
  carry the SameSite=Strict cookie anyway). For Phase 2b the Angular dev server must proxy `/api` to the API so both
  share one origin (`proxy.conf.json`), or CORS with credentials for an explicit origin list must be added
  deliberately (and the cookie's SameSite reviewed).

Teardown: `docker compose --profile dev down -v` (deletes the dev data).

### Qdrant

Qdrant (vector database for the RAG pipeline, REST on port 6333) runs in Compose, never natively. Image
`qdrant/qdrant:v1.20.4-unprivileged` (pinned; never `latest`; non-root uid 1000, bash present for the healthcheck), index
digest `sha256:da8c67842e3d12bf4c553f43187e5777a23eaa73a40ed9014a14f6d7198a048c` (recorded 2026-12-20; Testcontainers uses the
same tag, `QdrantFixture.Image`).

| Profile | Service | Published | Volume | Network |
|---|---|---|---|---|
| dev | `qdrant` | `127.0.0.1:6333` (loopback only) | `qdrant-data` at `/qdrant/storage` | default |
| deploy | `vectordb` | none | `vectordb-data` at `/qdrant/storage` | `backend` (internal) |

```bash
docker compose up -d qdrant                 # naming the service activates the dev profile
curl -fsS http://127.0.0.1:6333/readyz      # "all shards are ready"
docker compose port qdrant 6333             # 127.0.0.1:6333
docker compose --profile dev down           # keeps qdrant-data; add -v to delete the dev vectors
```

Both services: `restart: unless-stopped`, `cap_drop: [ALL]`, `no-new-privileges`, `pids_limit: 512`, healthcheck = bash
`/dev/tcp` `GET /readyz` expecting 200 (the probe needs no API key). The root filesystem is not read-only (Qdrant also writes
snapshot and temp files; only the storage volume is mounted). `QDRANT_API_KEY` is optional: when set, the container entrypoint exports it as
`QDRANT__SERVICE__API_KEY` and requests without the `api-key` header get 401 (verified; `/readyz` stays open); when unset or empty the variable is absent from the container (an empty `QDRANT__SERVICE__API_KEY` makes Qdrant log "api_key is set but empty"; verified no such line); leave it empty on loopback-only dev. It is listed in `SECRET_KEYS` of `scripts/deploy-local.mjs`, so CI masks it and scans logs for it if it is ever set. The adapter rejects collection names outside `^[a-z0-9_-]{1,64}$`, a non-finite score threshold and a limit below 1, and drops any hit whose payload falls outside the search filter. The application reads `Qdrant__BaseUrl` (default `http://localhost:6333`; in the deploy profile
`http://vectordb:6333`), `Qdrant__ApiKey` and `Qdrant__TimeoutSeconds` (30). The deploy API and Worker do not call Qdrant yet
(Tasks 6 and 9), so `/health/ready` does not depend on it; `node scripts/deploy-local.mjs up` still waits for `vectordb` to be
healthy. One collection per embedding model and dimension (cosine); payload indexes on `knowledgeBaseId`, `documentId`,
`versionId` (uuid) and `isActive` (bool). Vectors are derived data: SQL stays the authority and a reset volume is rebuilt by
the index rebuild flow (Task 7).

### Ollama

Ollama runs natively on Windows, outside Compose (unchanged). The API on the host uses
`http://localhost:11434`. A container that needs host Ollama must use
`http://host.docker.internal:11434`. In the deploy profile both the `api` and the `worker` do (the admin route `GET /api/admin/dependencies` shows whether Ollama and its two models are reachable; `Rag:MaxAnswerTokens` (700) caps one answer, `Rag:MaxContextTokens` (3000 estimated tokens) bounds the prompt context so system rules + question + context + answer fit `NumCtx` 6144).

Models (ADR 0002): `ollama pull bge-m3` (embeddings, 1024 dimensions) and `ollama pull qwen3:8b` (chat); the `ollama pull`
download is local only. Settings (`Ai__Ollama__*`, defaults in `appsettings.json`): `BaseUrl`, `ChatModel`, `EmbeddingModel`
(`bge-m3`), `EmbeddingDimensions` (1024), `TimeoutSeconds` (180, per attempt), `MaxConcurrentChats` (2), `QueueWaitSeconds`
(60), `NumCtx` (6144), `KeepAlive` (30m, sent in every embed and chat request; a duration such as `30m` or `-1m` goes out as a JSON string, a whole number of seconds such as `-1` as a JSON number, because Ollama answers 400 for a number sent as a string), `QueryTimeoutSeconds` (30) and `QueryMaxRetries` (1) for query embeddings, `EmbeddingBatchSize` (16), `QueryPrefix`/`DocumentPrefix` (empty; `nomic-embed-text` needs
`search_query: ` / `search_document: `). The adapters retry connection errors and 5xx (and embedding timeouts, not chat timeouts) three times (200 ms x 2^n),
never log or return request or response text, and `OllamaHealthCheck` (tag `dependencies`, not `ready`) reports a missing
host or model without affecting `/health/ready`.

**Warning (8 GB GPUs): keep `Ai__Ollama__NumCtx` at 6144 or below.** Measured on an RTX 5050 Laptop 8 GB (same `num_ctx` on every
call, order embed, chat, embed, chat, embed): with `num_ctx` 4096 and 6144 both `bge-m3` (0.66 GB) and `qwen3:8b`
(5.58 / 5.88 GB) stay resident and warm calls take 0.04-0.10 s; with 8192 they evict each other on every call (11-15 s each).
Cold first calls: embed about 5 s, chat about 15-17 s. A higher value is not rejected, but a warning is logged when the Ollama options are first resolved (by the first embedding or chat call or health check; hosts do not resolve them eagerly at startup yet, a later task may). Every chat call sends the same `num_ctx` and `keep_alive` (a different value reloads the model). Raw table:
ADR 0002. Tests that need
Ollama (`OllamaLiveTests`) are skipped with a visible reason when Ollama or a model is missing (CI has none); point them at
another host with `Ai__Ollama__BaseUrl`.

## CI (GitHub Actions)

`.github/workflows/ci.yml` runs on every push and pull request with `contents: read`
permissions: checkout, `setup-dotnet` (SDK from `global.json`), restore,
`dotnet build -c Release --no-restore`, `dotnet test -c Release --no-build` (all test projects,
including architecture tests; Testcontainers uses the runner's Docker). No secrets are used.
A second job, `frontend`, runs `npm ci`, `npm run lint`, `npm run test:ci` and `npm run build` in
`frontend/enterprise-rag-web` on Node 24.x (Active LTS; Node 26 is used locally but is not LTS yet).

A third job, `e2e` ("End-to-end (Playwright)", `needs: [build-test, frontend]`, 30-minute timeout), runs the full-stack
Playwright suite: a SQL Server **service container** (`mcr.microsoft.com/mssql/server`, the same tag as
`docker-compose.yml`, port 1433, `sqlcmd` health check) -> `node scripts/e2e-stack.mjs --ci` (migrations into a fresh
`EnterpriseRagE2e` database, API in Release on `127.0.0.1:5180` with `RateLimit__LoginPermitsPerMinute=1000` /
`RateLimit__RefreshPermitsPerMinute=3000` - E2E only, production keeps 10/30) -> readiness wait (max 180 s) ->
`npm run e2e` -> HTML report, traces/screenshots and the stack log uploaded as artifacts (3 days; they can contain traces with the run's generated credentials). The database is fresh
per run because the service container is ephemeral. Details and how to reproduce a CI failure: `docs/FRONTEND.md`
"E2E tests".

Secrets in the `e2e` job: still no repository secrets. The JWT signing key and the E2E admin passwords are generated per
run (`openssl rand`, `e2e-stack`) and masked with `::add-mask::` before anything could print them. The SA password is
the exception, on purpose: GitHub service containers start before any step and cannot read step outputs or
`$GITHUB_ENV`, so a value generated in a step cannot reach `MSSQL_SA_PASSWORD`. The workflow therefore defines a
**CI-only throwaway** derived from the run id (`E2e-<run_id>-Strong!1`, different per run). Because the run id is
public, anyone can derive the value: it is **not a secret and gets no protection**. The `::add-mask::` in the job's first
step is cosmetic only (it keeps the literal out of later log lines); the service container was already created with the
value before any step ran. This is acceptable only because the container exists only for that job on that runner, is
not reachable from outside, and holds only generated test data. Never reuse that pattern for a real credential or
server: use an encrypted repository/environment secret.

A fourth job, `container-smoke` ("Container deployment smoke test", `needs: [build-test, frontend]`, 30-minute timeout),
proves the shipped containers work together: `node scripts/deploy-local.mjs env` generates the deployment secrets inside
the runner (CSPRNG, git-ignored `.env`), a step that prints only `::add-mask::` commands masks them, `deploy-local.mjs up`
builds all four images from their Dockerfiles and starts db -> migrate -> api + worker -> web, and `deploy-local.mjs smoke`
runs the deployed Playwright project (seed-admin sign-in, forced password change, second browser context, security
headers, proxy allow-list) against the real nginx entry point. Always (even on failure): `docker compose --profile deploy
ps` and the last 200 log lines of each service are printed, a step fails the job if any generated secret (or the rotated
admin password) appears in those logs (it prints only the key name), and `reset --yes` removes containers and volumes.
No layer cache is used (plain `compose build`; no registry, no `docker login`, nothing is pushed) to keep the job simple;
the measured duration (about 2.5 to 3 minutes on a cold runner) is noted in `docs/PROJECT_PROGRESS.md`. An informational step (2-minute timeout) records the exit code of the
API image started without configuration on native Linux (non-zero; observed as 139 on Docker Desktop and, via the notice annotation, on GitHub ubuntu-latest).
If the secret check finds a value it deletes the log file, so the failure-only artifact upload publishes nothing.
**No Playwright report or test results are uploaded for this project** (form fills and screenshots could show the admin
passwords; traces are off); on failure only a text file with the container state and the service logs is kept (3 days).

## Frontend (dev)

Prerequisites: Node >= 22.22.3 (24 or 26 also fine) and npm 11. From `frontend/enterprise-rag-web`:

- `npm ci` - install exact locked dependencies.
- `npm start` - dev server on http://localhost:4200; `proxy.conf.json` forwards `/api` and `/health`
  to the API at `http://127.0.0.1:5180` (start the API first).
- `npm run test:ci` - single non-interactive run (Vitest + jsdom), exits non-zero on failure.
- `npm run lint` - angular-eslint, `scripts/check-no-unsafe.mjs` and its self-test (bans `innerHTML`,
  `bypassSecurityTrust`, `eval(`, token/password in web storage).
- `npm run build` - production build into `dist/`.

To point at another API, edit the `target` values in `proxy.conf.json` (or run
`npx ng serve --proxy-config <other-file>.json`).

### Full-stack local run (API + Angular)

Start order: (1) Compose SQL and migrations (above), (2) the API, (3) `npm start`.

1. API, in Release, from the API project directory (so `appsettings.json` is found), without the launch profile, with
   the env vars from the table above:
   `cd src/EnterpriseRag.API && ASPNETCORE_URLS=http://127.0.0.1:5180 dotnet run -c Release --no-launch-profile`.
   5180 is the port `proxy.conf.json` expects (the API launch-profile port).
2. `cd frontend/enterprise-rag-web && npm ci && npm start`, then open http://localhost:4200 (the client) - the API is
   reached through the proxy at `http://localhost:4200/api/...` and `/health/ready`.
3. First sign-in of the seeded admin (`Seed__AdminEmail` / `Seed__AdminPassword`): the login succeeds with
   `mustChangePassword: true`, the client sends you to the change-password screen, and every other API call answers 403
   `password-change-required` until you change the password (the same access token works afterwards).
4. Cookie note: the refresh cookie is `Secure`. Browsers accept and send `Secure` cookies on `http://localhost`, so the
   dev setup works; curl over http does not resend it automatically, pass `-H "Cookie: refresh_token=..."` manually to
   `/api/auth/*`.
5. Stop both processes; `docker compose --profile dev down -v` deletes the database; delete the throwaway `.env`.

Verified on 2026-11-23 with curl through the proxy (see `docs/PROJECT_PROGRESS.md`).


## Reverse proxy and client IP
The web image (nginx) proxies `/api/` and `/health/live|ready` to the API and sets `X-Forwarded-For $remote_addr` (replaced,
never appended), `X-Real-IP` and `X-Forwarded-Proto`. The API ignores these unless `ForwardedHeaders__Enabled=true` with
`ForwardedHeaders__KnownNetworks__N` / `__KnownProxies__N` naming the proxy; the Compose deploy profile uses the Docker
private ranges `172.16.0.0/12`, `10.0.0.0/8`, `192.168.0.0/16`. Without it every client shares one per-IP rate-limit
bucket. nginx re-resolves `API_UPSTREAM` every 10 s via the Docker resolver (`NGINX_RESOLVER`, default 127.0.0.11). The `/api/` location waits up to 330 s (`proxy_read_timeout`/`proxy_send_timeout`) because one answer can legitimately take chat slot wait 60 s + query embedding up to 2 x 30 s + chat 180 s = 300 s at the API; a shorter proxy timeout would turn a slow answer into an nginx 504 that is not an API problem response (`scripts/nginx-config.test.mjs` pins the relation).

## Deployment (Docker Compose, single machine)

The Compose profile `deploy` runs the current application on one machine: SQL Server, a one-shot migration job, the
API, the Worker and the web UI (nginx serving the Angular build and proxying `/api` and `/health` on the same origin,
so there is no CORS and the `SameSite=Strict` refresh cookie works). Images: `deploy/migrate/Dockerfile`,
`src/EnterpriseRag.API/Dockerfile`, `src/EnterpriseRag.Worker/Dockerfile`, `frontend/enterprise-rag-web/Dockerfile`.

### Commands

Prerequisites: Docker Desktop (Windows/macOS) or Docker Engine with the Compose v2 plugin (Linux), and Node (any
supported version) for the helper. From the repository root (PowerShell, cmd or bash; same commands):

```bash
node scripts/deploy-local.mjs up          # creates .env if needed, builds, starts, waits until ready, prints the URL
node scripts/deploy-local.mjs status      # containers + health
node scripts/deploy-local.mjs logs api    # last 200 lines (db, migrate, api, worker, web, vectordb; all without a name)
node scripts/deploy-local.mjs smoke       # deployed smoke test (Playwright, needs `npm ci` in the frontend once)
node scripts/deploy-local.mjs down        # stop + remove containers, KEEP data
node scripts/deploy-local.mjs reset --yes # stop + DELETE the deploy data (database, documents)
node scripts/deploy-local.mjs up --no-build   # restart from the existing images
```

Without the helper: create `.env` (`node scripts/deploy-local.mjs env`, or copy `.env.example` and replace every
`CHANGE_ME`), then `docker compose --profile deploy up -d --build` (add `--wait` to block until healthy), stop with
`docker compose --profile deploy down`, wipe with `docker compose --profile deploy down -v`.

Open `http://localhost:8080` (`WEB_PORT`). Sign in as `SEED_ADMIN_EMAIL` (default `admin@local.test`) with
`SEED_ADMIN_PASSWORD` from `.env`; the first sign-in forces a password change, after which the `.env` value no longer
works (it is only used to seed an EMPTY database). The helper prints the email and where the password is, never the
password.

Measured on the development machine (Windows 11, Docker Desktop 29.9, 24 CPUs/8 GB for Docker, 2026-12-16): `up` from
empty volumes with cached images 16-17 s; with `--build` and cached layers (only the web image rebuilt) 73 s; `down`
+ `up --no-build` with data 19 s. A cold first build is several minutes (Task 1: api 1m51s, worker 1m11s, migrate
5m20s incl. base-image pulls, web 1m04s); the helper's readiness wait is bounded at 10 minutes after `compose up`.

### `.env` (git-ignored; `.env.example` documents every key)

`node scripts/deploy-local.mjs env` creates `.env` with CSPRNG values (exclusive create, mode 600 where the OS supports
it), or updates an existing one in place: missing keys are appended and **placeholder secrets** (`MSSQL_SA_PASSWORD`,
`JWT_SIGNING_KEY`, `SEED_ADMIN_PASSWORD` containing `CHANGE_ME` in any case, or equal to the `.env.example` value) are
replaced; every other line, comment and value stays as it is. `up` adds missing keys but never replaces anything: it
**refuses** placeholder secrets (a copied `.env.example` would otherwise deploy with a publicly known JWT key and
passwords) and names the key and the fix (`env`). Validation (before every `up`): SA password at least 8 characters
with 3 of upper/lower/digit/symbol (SQL Server would otherwise restart in a loop) and none of `$`, backtick, `"`, `'`,
`\`, `;` or whitespace; JWT key at least 32 bytes; admin password 12-128 characters with upper/lower/digit; JWT key and
admin password without `$`, backtick, `"`, `'`, `\` or whitespace. Self-tests: `node --test scripts/deploy-local.test.mjs`
(also run by the frontend `npm run lint` via `test:deploy-helper`). Defence in depth: the API refuses to start when
`Jwt:SigningKey` contains `CHANGE_ME`. If `env` replaces `MSSQL_SA_PASSWORD` after a database volume was created, that
volume keeps the old password: `reset --yes` it. Generated passwords use letters, digits, `-` and `_` only (safe in the connection string, in Compose
interpolation and in shells) and always contain upper, lower, digit and symbol.

| Variable | Default / generated | Used as |
|---|---|---|
| `MSSQL_SA_PASSWORD` | generated, 28 chars | `db` SA password and `Database__ConnectionString` (`Server=db,1433;Database=EnterpriseRag;User Id=sa;...;TrustServerCertificate=True;Encrypt=True`); shared with the dev profile. Fixed when the volume is created |
| `JWT_SIGNING_KEY` | generated, 48 random bytes base64url | `Jwt__SigningKey` (>= 32 bytes) |
| `JWT_ISSUER`, `JWT_AUDIENCE` | `EnterpriseRag` | `Jwt__Issuer`, `Jwt__Audience` |
| `SEED_ADMIN_EMAIL` | `admin@local.test` | `Seed__AdminEmail` |
| `SEED_ADMIN_PASSWORD` | generated, 24 chars | `Seed__AdminPassword` (only used while the database has no users) |
| `BIND_ADDRESS` | `127.0.0.1` | host address of the web port. `0.0.0.0` exposes plain HTTP to the network: only behind a TLS proxy |
| `WEB_PORT` | `8080` | host port of the web UI |
| `API_UPSTREAM` | `http://api:8080` | nginx proxy target |
| `APP_VERSION`, `GIT_REVISION` | `0.0.0-local`, current commit (helper) | OCI image labels |

Fixed in `docker-compose.yml` (not secrets): `ASPNETCORE_ENVIRONMENT=Production`, `ForwardedHeaders__Enabled=true` with
`__KnownNetworks__0..2` = `172.16.0.0/12`, `10.0.0.0/8`, `192.168.0.0/16`. `RateLimit__*` is deliberately not set
(production defaults 10/30 per minute). Placeholders for later phases are commented in `.env.example`
(`Ai__Ollama__BaseUrl=http://host.docker.internal:11434`); `Storage__*` is fixed in the Compose file (local volume).

Only `MSSQL_SA_PASSWORD` uses Compose's `${VAR:?message}`: Compose interpolates the whole file for every command, so
`:?` on deploy-only values would break `docker compose up -d sqlserver` for a dev `.env` that holds only the SA
password. A missing/short `JWT_SIGNING_KEY` or missing `SEED_ADMIN_PASSWORD` (empty database) stops the API at startup
with its validation message (`docker compose --profile deploy logs api`), and the helper validates `.env` before `up`.

### Services

| Service | Image | Network(s) | Published | Health check | Restart |
|---|---|---|---|---|---|
| `db` | `mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04` | backend | none | `sqlcmd SELECT 1` | unless-stopped |
| `migrate` | `enterprise-rag-migrate:local` (EF bundle) | backend | none | - (one-shot, must exit 0) | no |
| `api` | `enterprise-rag-api:local` | backend, frontend, egress | none | bash `/dev/tcp` `GET /health/ready` = 200 | unless-stopped |
| `worker` | `enterprise-rag-worker:local` | backend, egress | none | heartbeat file younger than 2 min | unless-stopped |
| `web` | `enterprise-rag-web:local` (nginx-unprivileged) | frontend | `${BIND_ADDRESS:-127.0.0.1}:${WEB_PORT:-8080}->8080` | busybox `wget` `/health/ready` through nginx | unless-stopped |
| `vectordb` | `qdrant/qdrant:v1.20.4-unprivileged` | backend | none | bash `/dev/tcp` `GET /readyz` = 200 | unless-stopped |

Start order (`depends_on`): `db` healthy -> `migrate` completed successfully -> `api` (also after `vectordb` has STARTED, not healthy: the API must become ready even when Qdrant is slow or down) and `worker` (after `vectordb` healthy) -> `api` healthy ->
`web`. A failed migration stops the start (`compose up` fails, the helper points to `logs migrate`). Migrations are
idempotent (second run: "No migrations were applied. The database is already up to date.").

Health checks:
- `api`: the image has no curl/wget (deliberately), but bash is present, so the check opens `/dev/tcp/127.0.0.1/8080`,
  sends `GET /health/ready` and requires `200` in the status line (200 only when SQL answers). Interval 15 s, start
  period 90 s with 3 s probes during it, 4 retries.
- `web`: `wget` from busybox against `http://127.0.0.1:8080/health/ready` exercises nginx, the proxy, the API and the
  database in one probe (the user-facing health).
- `worker`: `find /tmp/worker-heartbeat -mmin -2` (a 30 s timer and every loop pass touch the file: this proves process and thread-pool liveness only, not that the loop makes progress; the stale sweep guards progress). Previously none: no endpoint, so a probe could only restate
  "the container runs"; the restart policy handles a dead process.
- `db`: `sqlcmd SELECT 1` (as in dev).

Networks: `backend` is `internal: true` (no route to the outside world; verified: the worker gets "Network is
unreachable" for an internet address, the web container cannot resolve `db`); `frontend` connects only `web` and
`api`. The `egress` network (not internal) is attached to the worker and the api only (nothing else), so they can reach host Ollama via `host.docker.internal` (`extra_hosts: host-gateway`): the worker to embed documents, the api to embed questions and call the chat model. **Trade-off:** Docker cannot restrict a non-internal network to one destination, so these two containers can reach the whole outside world, and `host.docker.internal` reaches every port the host listens on (see SECURITY.md). Not done, future hardening: a host firewall rule on the bridge that allows only the Ollama port, or an Ollama-only forward proxy on an internal network. Qdrant is reached over `backend` (`http://vectordb:6333`, `Qdrant__BaseUrl` is fixed in the file; `Qdrant__ApiKey` comes from `.env`). The api and the worker take the SAME `OLLAMA_BASE_URL`, `EMBEDDING_MODEL` and `EMBEDDING_DIMENSIONS` from `.env`; `CHAT_MODEL` (default `qwen3:8b`) is read by the api only. Neither Ollama nor Qdrant is contacted at startup and neither is part of `/health/ready`, which is why the container smoke test passes without Ollama (the admin-only `GET /api/admin/dependencies` reports them separately).

Volumes: `db-data` (deploy database, `/var/opt/mssql`) and `documents-data` (mounted read-write at
`/var/lib/enterprise-rag/documents` in `api` and `worker`, for document storage). The API and Worker images create
that directory owned by uid 1654 (mode 750), and Docker copies the ownership into a new, empty named volume on first
mount, so the non-root apps can write to it despite `read_only: true` (verified in both containers). Dev data lives in
the separate `sqlserver-data` volume. `down` keeps volumes; `reset --yes` / `down -v` deletes only the deploy volumes.

### Hardening (verified with `docker inspect` / `docker exec id`)

| Control | db | migrate | api | worker | web |
|---|---|---|---|---|---|
| User | `mssql` (10001) | 1654 | 1654 | 1654 | 101 |
| Read-only root fs | no (SQL Server writes outside its data dir) | yes | yes | yes | yes |
| tmpfs | - | `/tmp` | `/tmp` | `/tmp` | `/tmp`, `/var/cache/nginx` and `/etc/nginx/conf.d` (`uid=101,gid=101`) |
| `cap_drop: [ALL]` | yes, + `NET_BIND_SERVICE` (see below) | yes | yes | yes | yes |
| `no-new-privileges` | yes | yes | yes | yes | yes |
| `pids_limit` / memory | - / - | 256 / 512m | 512 / 1g | 256 / 1g (a 50 MiB PDF peaks near 100 MiB plus parser overhead) | 128 / 256m |
| Host port | none | none | none | none | loopback 8080 only |

`/opt/mssql/bin/sqlservr` carries the file capability `cap_net_bind_service=ep`; with an empty bounding set the kernel
refuses to exec it ("Operation not permitted", container restart loop), so `db` keeps exactly that capability. tmpfs
mounts use Docker's defaults (`rw,nosuid,nodev,noexec`). No secret is in an image layer (`docker history`), in the
committed files or in the container logs (checked by searching for the generated values). Secrets are passed as
environment variables, so anyone with access to the Docker daemon can read them with `docker inspect`; Docker access
equals root on the host anyway.

### Not covered (yet)

- **TLS / HSTS**: the stack speaks plain HTTP on loopback. For any real deployment put a TLS-terminating reverse proxy
  in front of `web` (and add HSTS there). nginx in `web` **replaces** `X-Forwarded-For` with its peer address, so behind
  another proxy the API would see that proxy's address as the client: configure nginx `real_ip` (`set_real_ip_from
  <proxy>`, `real_ip_header X-Forwarded-For`) for the outer proxy first, otherwise every client shares one rate-limit
  bucket. Also set `X-Forwarded-Proto` correctly in the outer proxy.
- **Backups**: none automated. The database is the `enterprise-rag_db-data` volume; a manual `sqlcmd BACKUP DATABASE` /
  `RESTORE` procedure (verified, bash and PowerShell) is in the README section "Data, backup, restore, upgrades, logs";
  `reset --yes` deletes the volume irrevocably.
- **Scaling / HA**: one replica per service, one machine; no orchestrator, no shared storage beyond the local volume.
- Data-protection keys of ASP.NET Core are ephemeral (in-memory) - harmless today (no protected payloads persist).
- Ollama is not part of the stack (it runs on the host and is reached via `host.docker.internal`; `ollama pull bge-m3 qwen3:8b` first).
  The Worker (indexing) and the API (questions) call Qdrant and, via the egress network, host Ollama. Without Ollama: documents stay `Uploaded` (the Worker retries), questions get a 503 `embedding_unavailable`, the rest of the application works.

### Smoke test

`node scripts/deploy-local.mjs smoke` runs `e2e/deployed-smoke.spec.ts` (project `deployed`) against the running stack;
it changes the seeded admin password once per stack lifetime. Details: `docs/FRONTEND.md` "Deployed-stack smoke test".
