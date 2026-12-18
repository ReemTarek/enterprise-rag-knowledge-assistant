# Frontend (Angular client)

Setup, run and test commands for the whole repository are in the root [README](../README.md).

## Purpose
`frontend/enterprise-rag-web` is the browser client of Enterprise RAG. Phase 2b delivers the shell and everything the
Phase 2a API offers: sign-in, forced password change, knowledge bases with membership, admin user management, and
Arabic / English / German with right-to-left layout. Phase 3 adds the documents tab; chat (Phases 4-5) is not built yet.

Stack: Angular 22.3 (standalone components, zoneless change detection, signals), Angular Material, SCSS,
`@jsverse/transloco` (runtime i18n), Vitest + jsdom for tests, angular-eslint.

## Folder structure (`frontend/enterprise-rag-web/src`)
```
app/
  core/
    api/         ApiClientService (typed HTTP + ETag/If-Match helpers), ApiError, problem types, messageKeyFor
    auth/        AuthStore (in-memory token + user signals), AuthService, authInterceptor, guards
    i18n/        LanguageService (ar/en/de, dir switching), transloco providers, locale data
    navigation/  safe-return-url (returnUrl sanitiser), AppTitleStrategy (route titles are translation keys)
  layout/shell/  toolbar, navigation, language switcher, outlet for signed-in pages
  features/
    auth/        login, change-password
    knowledge-bases/  list, create dialog, detail (+ documents tab, members tab, role changes, user picker)
    documents/   DocumentsApi, UploadQueue (per tab), documents tab, dropzone, versions dialog, rename dialog, FileSaver
    admin/       users table, create-user dialog, one-time temporary-password dialog
    settings/    language and account page
  shared/        confirm dialog, error banner, language switcher, user picker, forbidden, not-found, validators (notBlank)
assets/i18n/     en.json, de.json, ar.json
scripts/         check-no-unsafe.mjs (+ self-test), check-i18n-parity.mjs (+ self-test),
                 problem-types-sync.test.mjs (PROBLEM_TYPES vs the server's ProblemTypes.cs)
proxy.conf.json  dev-server proxy for /api and /health
```

## Auth and token model
- The **access token (JWT, 15 min) lives only in memory** (`AuthStore`, a private field; the store exposes no token
  signal). Nothing is written to `localStorage`, `sessionStorage` or IndexedDB; the `check:unsafe` guard fails lint/CI
  (`npm run lint`, not `ng build`) if a token or password is put in web storage. The only persisted value is the chosen language (`localStorage['lang']`).
- The **refresh token is an `HttpOnly; Secure; SameSite=Strict; Path=/api/auth` cookie** set by the server. JavaScript
  never sees it. After a page reload the app calls `POST /api/auth/refresh` (cookie sent by the browser) in an app
  initializer (`restoreSession`) to get a new access token.
- All `/api/*` calls go through `authInterceptor`, which adds the bearer header, refreshes once on 401 and retries
  once. Concurrent 401s share one refresh request (single-flight inside `AuthService.refresh`); every request waiting
  on it gets the same outcome.
- **Only a rejected cookie ends the session.** A refresh answered with 400/401/403 signs the user out. A refresh that
  fails with a network error, 429 or 5xx keeps the session (token and user stay in the store, no navigation): the
  waiting requests fail with the refresh's own `ApiError` (so the user sees "cannot reach the server" / "too many
  requests" rather than "session expired"), and the next 401 tries the refresh again. This matters because the refresh
  limit (30/min) is per client IP, and behind one proxy all users share that bucket until Phase 11.

```
request /api/x  ->  interceptor: not /api/ ?  -> pass through untouched (assets, i18n json)
                    attach Authorization: Bearer <in-memory token>  (not for login/refresh/logout)
                         |
                    server answers
   2xx -------------------+--------> deliver
   401 (had a token) -----+--> already retried once? -> end session -> /login?returnUrl=...
                          |      signed out meanwhile? -> fail with the 401, nothing else
                          |      token already replaced by another refresh? -> retry with the new token
                          |      else AuthService.refresh()  (single-flight: all waiting requests share it)
                          |          refresh ok                    -> retry request once with the new token
                          |          logout happened during it     -> token dropped, fail with the 401 (no redirect)
                          |          refresh 400/401/403           -> end session -> /login?returnUrl=...
                          |          refresh network/429/5xx       -> keep session, fail with the refresh's ApiError
   403 password-change-required -> AuthStore.mustChangePassword = true -> /change-password
   other 4xx/5xx/network --------> mapped to ApiError and rethrown (components show messageKeyFor(error))
```

- **Logout** (`AuthService.logout`, shell menu): clears the store **synchronously** (before any network call, even if
  nobody subscribes) and detaches the in-flight refresh, then sends `POST /api/auth/logout` as a best-effort revoke with
  a 5 s timeout (`LOGOUT_TIMEOUT_MS`); errors and timeouts are swallowed. The shell navigates to `/login` immediately,
  so "Sign out" works even when the API is down. Trade-off: if the revoke never reaches the server, the HttpOnly
  refresh cookie (which JavaScript cannot delete) stays valid until it expires, and reloading the app would restore the
  session from it (see Known limitations).
- **Session generation.** `AuthStore.clear()` increments a generation counter. Every token request
  (`refresh`/`restoreSession`) captures it when it starts; if it changed by the time the response arrives (logout in
  between), the new token is dropped and the caller gets a 401 `ApiError`. A refresh still in flight therefore cannot
  sign the client back in after logout, and the interceptor never retries with such a token.

## Forced password change
The seeded admin and every admin-created or admin-reset user have `mustChangePassword = true`. The server enforces it
(every endpoint except `POST /api/auth/password`, `GET /api/me` and the auth endpoints returns 403
`password-change-required`); the client mirrors it so the user is never shown pages that cannot work.
1. Login response (or, after a reload, the refresh response of `restoreSession`) carries `mustChangePassword: true`;
   `AuthStore` records it and `GET /api/me` keeps it.
2. `mustChangeGuard` (on the signed-in parent route's `canActivateChild`) redirects every child except
   `/change-password` there, including `/admin`, `/settings`, `/forbidden` and unknown URLs. This is pinned by
   router-level tests.
3. The change form applies the same password policy as the server (12-128 characters, ASCII upper/lower/digit), calls
   `POST /api/auth/password`, then clears the flag and navigates to the sanitised `returnUrl` or `/`.
4. If the server answers 403 password-change-required for any call, the interceptor sets the flag and navigates to
   `/change-password`.

## i18n and RTL
- Runtime translations (Transloco); the language can change without a rebuild. Files: `src/assets/i18n/{en,de,ar}.json`,
  nested keys (`feature.section.key`), parameters `{{name}}`. Route titles are keys resolved by `AppTitleStrategy`.
- `LanguageService` sets `<html lang>` and `<html dir>` (`rtl` for Arabic); styles use logical properties
  (`margin-inline-start`, ...) so layout flips without separate CSS. `LanguageService` does **not** register Angular
  locale data: `core/i18n/locale-data.ts` calls `registerLocaleData` for `ar` and `de` as a side effect of being
  imported, and is imported by the lazy chunks that format dates (`kb-list`, `kb-detail`, `users`). **Any new component
  that uses `DatePipe` (or other locale-aware pipes) with `ar`/`de` must `import '.../core/i18n/locale-data';`**,
  otherwise the pipe throws for a missing locale when that chunk is the first to render a date.
- **Add a key:** add it to all three files, use `{{ 'a.b.c' | transloco }}`. `npm run i18n:check` (part of `lint`) and the
  `Translations_*` unit tests fail on a missing key, empty value or placeholder mismatch (the parity check).
- **Add a language:** add the code to `SUPPORTED_LANGUAGES` (and `RTL_LANGUAGES` if right-to-left) in
  `core/i18n/language.service.ts`, create `assets/i18n/<code>.json`, add it to `langs` in
  `scripts/check-i18n-parity.mjs`, add `language.name.<code>` to every file, and register locale data if dates or numbers
  are formatted.
- **Rule:** no user-visible English literals in templates or TypeScript; everything goes through translation keys.
  Server `detail` text is never shown; messages are chosen from the problem `type`.

## Routing and guards
| Path | Guard(s) | Notes |
|---|---|---|
| `/login` | `anonymousGuard` | signed-in users are redirected away |
| `` (shell, all children below) | `authGuard` (canActivate), `mustChangeGuard` (canActivateChild) | redirect `/` -> `/knowledge-bases` |
| `/change-password` | (inside shell) | the only child reachable while a change is due |
| `/knowledge-bases`, `/knowledge-bases/:id` | (inside shell) | lazy; members tab, role change, remove |
| `/admin/users` | `adminGuard` | lazy; Admin role only (server still enforces) |
| `/settings` | (inside shell) | language and account |
| `/forbidden`, `**` | (inside shell) | 403 and 404 pages |

`returnUrl` is sanitised (`safe-return-url.ts`): only paths starting with a single `/`, rejecting `//`, `/\` and
absolute URLs; navigation uses `navigateByUrl`.

## Error handling
The interceptor converts every `HttpErrorResponse` to an `ApiError` (`status`, `type`, `title`, `correlationId`, field
`errors`, `isPasswordChangeRequired`). Network failures get a synthetic `NETWORK_ERROR_TYPE`. `PROBLEM_TYPES` lists the
server's problem-type URIs. Drift is checked by `scripts/problem-types-sync.test.mjs` (`npm run test:guard`, part of
`npm run lint`), which reads `src/EnterpriseRag.API/Http/ProblemTypes.cs` from the repository and compares the URIs; it
skips with a message when that file is absent (frontend folder used on its own), so then drift is caught only by review.
The unit test `ProblemTypes_MatchServerUris` compares against a hand-copied list and pins the client values. Components call
`messageKeyFor(error)` to get a translation key (`errors.validation`, `errors.notFound`, `errors.conflict`, ...) and show
it through the shared error banner; for 5xx the correlation id is shown so support can find the server log. `409`
(conflict), `412` (stale `If-Match`) and `428` (missing precondition) have distinct messages.

Members tab: a 403/404 on add, role change or remove shows its translated message and asks the detail page to re-read
the knowledge base. A demoted owner thereby gets the new `myRole` and the owner controls disappear; a KB that is gone or
no longer visible turns into the Not Found page. A 404 on role change/remove shows the generic not-found text (it may be
the KB route, so the client does not claim "no longer a member") and reloads the list; a 404 on add means the picked
user was not found.

## Testing
- `npm run test:ci` - single run, Vitest + jsdom, 41 files / 358 tests (Phase 3 Task 7). Component specs use
  `HttpTestingController`; guards and the interceptor are also tested on the real router (`RouterTestingHarness`);
  dialogs that must not be dismissable are pinned (the Escape key is dispatched on `body`, where CDK listens).
- `npm run lint` - `ng lint` (angular-eslint), `check:unsafe` (bans `innerHTML`, `bypassSecurityTrust*`, `eval(`, tokens
  or passwords in web storage), `test:guard` (`node --test scripts`: 6 unsafe-guard tests + 4 i18n-parity tests +
  2 problem-type drift tests + 2 E2E unique-name tests), `i18n:check`.
- `npm run build` - production build. `npm audit --omit=dev --audit-level=high` should report no high issues.
- CI job `frontend` (`.github/workflows/ci.yml`) runs `npm ci`, lint, test:ci, build on Node 24.x. **It has not run on
  GitHub yet.**
- `npm run lint` also runs `e2e:typecheck` (`tsc -p e2e/tsconfig.json`; Playwright itself only transpiles) and
  `ng lint` covers `e2e/**/*.ts` and `playwright.config.ts`. The unsafe guard and the i18n parity check scan `src/` only.

## E2E tests (Playwright, full stack)

`frontend/enterprise-rag-web/e2e/` holds `@playwright/test` specs (with `@axe-core/playwright` for accessibility) that
drive Chromium against the **real** stack: SQL Server (Docker) -> migrated database -> API in Release -> Angular dev
server with the same-origin proxy. Nothing is mocked for the main flows; test data is created through the public API.

**Prerequisites:** Docker Desktop (running), the .NET SDK from `global.json`, Node 24 or 26, `npm ci`, and once
`npx playwright install chromium` (`--with-deps` on Linux).

**Run locally** (two shells, from `frontend/enterprise-rag-web`):

1. `npm run e2e:stack` - `scripts/e2e-stack.mjs` (Node, no dependencies, Windows and Linux): if nothing listens on
   `127.0.0.1:1433` it runs `docker compose up -d sqlserver` (only in that case, when the repo-root `.env` is
   missing, it creates one with a random `MSSQL_SA_PASSWORD` - delete it after `docker compose --profile dev down -v`; if a SQL Server
   already runs and neither `.env` nor `Database__ConnectionString` gives its credentials, the script stops and says how
   to provide them) and waits for `healthy`; runs
   `dotnet tool restore`, `dotnet restore` (API project) and `dotnet ef database update` (Release) against a dedicated
   database **`EnterpriseRagE2e`** (so your `EnterpriseRag` dev data is never touched); generates a JWT signing key and the E2E admin credentials;
   builds and starts the API (`dotnet run -c Release --no-launch-profile` in `src/EnterpriseRag.API`,
   `http://127.0.0.1:5180`, seed admin = the E2E admin); waits for `/health/ready` and prints `stack ready`. Ctrl+C stops
   the API (the SQL container keeps running). Options: `--down` (also `docker compose --profile dev down` on exit, volume kept),
   `--fresh` (first `docker compose --profile dev down -v`: **deletes the dev SQL data volume, including the dev
   database**, and new credentials; the `deploy` profile stack and its volumes are not touched), `--ci` (no Docker; SQL must be reachable; `Database__ConnectionString` from the environment).
2. `npm run e2e` - Playwright starts `npm start` itself (or reuses a running dev server locally), then runs every spec.
   One file: `npm run e2e -- e2e/smoke.spec.ts`; one test: `npm run e2e -- -g "AdminStorageState"`.

If the API is not ready, global setup fails within 30 s with a message telling you to run `npm run e2e:stack`.

**Credentials and env vars.** No secret is committed. `e2e-stack` writes the generated credentials to the git-ignored
`e2e/.auth/stack.env.json` (passwords are never printed) and reuses them on the next start, because the API seeds the
admin only into an **empty** Users table: a database seeded with other credentials cannot be re-seeded. If the file is
missing but the database already has users, the script stops and tells you to use `--fresh`. Environment variables win
over the file:

| Variable | Default | Meaning |
|---|---|---|
| `E2E_BASE_URL` | `http://localhost:4200` | Angular dev server (the app and, via the proxy, `/api` and `/health`) |
| `E2E_PROD_PORT` | `4300` | production-build server for the `chromium-prod` project (`scripts/serve-dist.mjs`) |
| `E2E_API_URL` | `http://127.0.0.1:5180` | API, used for the readiness check (and the port `e2e-stack` binds) |
| `E2E_ADMIN_EMAIL` | `admin@e2e.test` | seeded E2E admin |
| `E2E_ADMIN_PASSWORD` | generated | seed password (`Seed__AdminPassword`) |
| `E2E_ADMIN_NEW_PASSWORD` | generated | the admin's password after global setup's forced change |
| `E2E_WORKERS` | `2` (local and CI) | worker override (e.g. `1` while debugging) |
| `E2E_DB_NAME`, `E2E_SQL_HOST`, `E2E_SQL_PORT` | `EnterpriseRagE2e`, `127.0.0.1`, `1433` | `e2e-stack` only |
| `Database__ConnectionString`, `Jwt__SigningKey` | built from `.env` / generated | `e2e-stack` passes them to migrations and the API |
| `RateLimit__LoginPermitsPerMinute`, `RateLimit__RefreshPermitsPerMinute` | `1000`, `3000` | `e2e-stack` passes them to the API (E2E only; production defaults 10 and 30) |
| `RateLimit__UploadPermitsPerMinute`, `Storage__Provider`, `Storage__Local__RootPath` | `1000`, `Local`, a per-run temp directory (removed on stop) | `e2e-stack` passes them to the API (document uploads; production default 20/min per user) |

**Global setup** (`e2e/global-setup.ts`) waits for `/health/ready`, then makes the admin usable idempotently (signs in
with the new password; if that is rejected, with the seeded one, and changes it), opens `/knowledge-bases` in a browser
to prove the session restores from the refresh cookie, and saves that state to `e2e/.auth/admin.json`.

**Sessions, storageState and rate limits.** The refresh cookie (`HttpOnly; Secure; SameSite=Strict; Path=/api/auth`,
stored for `localhost`) **rotates on every use**, and presenting an already-rotated cookie revokes the whole session
family (reuse detection). So a saved `storageState` can be used by one chain of contexts only, never by two tests in
parallel or twice in a row; a naive "one storageState for all tests" breaks from the second test on (verified). The
`adminPage` fixture therefore keeps one chain per worker: the first worker takes over `admin.json` (an exclusive
`admin.claimed` marker), other workers sign in once, and after each test the rotated state is read back from the context
for the next test, after in-flight requests settled (`networkidle`, max 5 s) so a refresh still on the wire cannot leave a
stale cookie (a test that signs out or fails restarts the chain with a new sign-in). **Rules for `adminPage` tests:**
end on an authenticated assertion (the page is signed in when the test ends), and never revoke the admin's own sessions
(no sign-out of the admin in a way other tests rely on, no reset/deactivate/password change of the E2E admin) - a test
that needs that must use its own user from `newUser()`. **Rate limits:** every local client of the suite shares one
IP, so the production per-IP limits (login + password change 10/min, refresh + logout 30/min; every page load costs one
refresh) would throttle the suite itself (a run spends about 12 login-bucket permits and 30+ refreshes). `e2e-stack`
therefore starts the API with `RateLimit__LoginPermitsPerMinute=1000` and `RateLimit__RefreshPermitsPerMinute=3000`
(a CI job that starts the API itself must set the same; **production keeps the defaults**, docs/SECURITY.md). The API
client (`e2e/support/api.ts`) still waits out a 429 (`Retry-After`) as a safety net. Specs should still create few users
(`newUser()` costs 2 logins), reuse the creation session (`asUser(user)`), keep UI sign-ins in one serial file, and
navigate inside the app instead of reloading (speed).

**Fixtures** (`e2e/support/fixtures.ts`): `adminPage`, `adminApi` (worker-scoped bearer client; on a 401 from
an expired 15-minute access token it signs in again once and repeats the call), `newUser({ role })` /
`userFactory.create(...)` (active user: created by the admin, temp password changed via the API; unique emails
`user-<runId>-w<workerIndex>-<n>-<random>@e2e.test`; `kbFactory` names use the same suffix, from
`e2e/support/unique.ts`: the worker index is unique per worker process and the random part guards the counter, which
restarts when Playwright replaces a worker after a failure or retry; checked by `scripts/e2e-unique.test.mjs`), `asUser(user)` (signed-in page in a new context), `apiAs(user)`,
`kbFactory.create(api, name)`. `e2e/support/console.ts` collects console errors; the only allowed one is the 401
network log of the anonymous session-restore refresh. Tag tests that must run at phone size with `@mobile` (project
`chromium-mobile`, Pixel 7); all others run in `chromium` (desktop).

**Debugging:** `npx playwright test --ui` (watch mode, time travel), `npx playwright test --headed --workers 1`,
`npx playwright test --debug -g "<name>"`; failing tests keep a trace and a screenshot in `test-results/`
(`npx playwright show-trace test-results/<test>/trace.zip`); `npm run e2e:report` opens the HTML report
(`playwright-report/`). `playwright-report/`, `test-results/` and `e2e/.auth/` are git-ignored; traces of UI sign-in
tests contain the generated per-run passwords of throwaway users. In CI, `failOnFlakyTests` is on: a test that only
passes on its retry fails the run.

**CI job `e2e` ("End-to-end (Playwright)", `.github/workflows/ci.yml`).** Runs after `build-test` and `frontend`
succeed, on `ubuntu-latest`, 30-minute timeout: a SQL Server service container (same image tag as `docker-compose.yml`,
health-checked with `sqlcmd`) -> `node scripts/e2e-stack.mjs --ci` in the background (migrations, API in Release with
the raised E2E rate limits, generated admin credentials in `e2e/.auth/stack.env.json`) -> wait up to 180 s for
`stack ready` and `/health/ready` 200 (on timeout the last 100 lines of the stack log are printed) -> `npm run e2e` with
`CI=true` (retries 1, `forbidOnly`, Playwright starts `npm start` itself) -> stop the stack. The database is **fresh on
every CI run** (the service container is ephemeral), so users and knowledge bases never accumulate there. The JWT key is
generated with `openssl rand` and masked; the admin passwords are masked (`::add-mask::`) as soon as the file exists;
nothing prints them. Chromium is cached (`~/.cache/ms-playwright`, keyed on the locked `@playwright/test` version).

Artifacts (always uploaded, kept 3 days, on the run's summary page): `playwright-report` (HTML report: download, unzip,
`npx playwright show-report <folder>`), `playwright-test-results` (traces and screenshots of failed tests:
`npx playwright show-trace <test>/trace.zip`) and `e2e-stack-log` (migrations and API output). **Both
`playwright-report` and `playwright-test-results` can contain traces of failed tests, including network data**
(request/response bodies and headers: the generated, single-use E2E passwords and access/refresh tokens of that run's
ephemeral stack). Low risk, because these credentials exist only for that run's throwaway database, but treat the
artifacts as sensitive and do not attach them to public issues; hence the short retention. A newer push to the same
branch or PR cancels the older CI run (`concurrency`); runs on `main` are never cancelled.

**Reproducing a CI failure locally.** First rerun the same spec on a fresh database: `npm run e2e:stack -- --fresh`
(deletes the Compose SQL volume, see above), then `CI=true npm run e2e -- e2e/<file>.spec.ts` (CI mode = retries 1,
no dev-server reuse - stop your own `npm start`). If it passes on Windows but fails in CI, reproduce on Linux with Node
24 and the CI flow: start SQL (`docker compose up -d sqlserver`), copy the repository into a container file system
(bind mounts are very slow on Docker Desktop), e.g. `docker run -it mcr.microsoft.com/playwright:v<locked version>-noble bash` (Node and Chromium with its OS
dependencies), install the .NET SDK from `global.json` inside it, export `E2E_SQL_HOST=host.docker.internal` and
`Database__ConnectionString` for `host.docker.internal,1433` / `EnterpriseRagE2e` (SA password from `.env`), run
`node scripts/e2e-stack.mjs --ci &` and `CI=true npm run e2e`.

### Documents E2E (Phase 3 Task 7)

`e2e/documents.spec.ts` (27 tests: 26 desktop, 1 `@mobile`) and `e2e/documents-csp.spec.ts` (1 test, `@prod`) run against the real API, SQL Server and
**local object storage**: `scripts/e2e-stack.mjs` starts the API with `Storage__Provider=Local` and
`Storage__Local__RootPath` set to a fresh temp directory (created per stack run, removed when the stack stops) and
`RateLimit__UploadPermitsPerMinute=1000` (production default 20/min per user). A CI job that starts the API itself must
set the same variables (the `e2e` job uses the stack script, so nothing extra). Files are generated in memory
(`e2e/support/files.ts`: minimal PDF, a DOCX zip built with `node:zlib`, TXT, an executable renamed `.pdf`, empty and 26 MB
files, a Word package that declares 300 MB of content); no binary fixture is committed. Helpers: `e2e/support/documents.ts`
(`openDocuments`, `uploadViaUi`, `downloadFrom` = `waitForEvent('download')` + byte comparison, `dataTransferWith` for
drag and drop) and the document calls of `e2e/support/api.ts` (`uploadDocument`, `tryUpload`, `listDocuments`).

What is covered (all web-first assertions, no fixed sleeps; owner = admin chain, other roles through `newUser()` +
`asUser()`): upload of PDF, DOCX and TXT with size, type chip, "Uploaded - awaiting processing" and a **byte-equal download**
(file name preserved); Arabic file name (`bdi` display, same download name); `<img onerror>` and right-to-left-override
names render as text (no dialog, no markup); live-region announcement; keyboard-only picker; **rejections**: executable
renamed `.pdf` (415 `content_mismatch` shown in the queue, the empty `Failed` entry hidden behind the notice, shown with the
toggle, deleted), server problem types and codes through the API (415 `content_mismatch`/`unsupported_type`, 422 `empty`/`corrupt`,
413 `too_large` for 25 MiB + 1 byte (a far larger body makes the Angular dev proxy reset the connection while the API replies early; nginx caps the body itself), a lying part content type ignored), client pre-check (empty, 26 MB, `.exe`: no request sent) and the
server 413 path through the UI (Word package declaring 300 MB); duplicate content (409 message + link that opens the existing
document's versions); replace creating version 2 and 3 with the history dialog and both old versions downloadable; **rename
with a stale ETag between two browser contexts** (412 banner, nothing overwritten, Reload recovers); delete with
confirmation (cancel keeps it; 404 for details and content, absent from the list, same bytes uploadable again; the purge of
the files after the retention window is a backend test, not observable here); Viewer (no mutation controls in the DOM, no
file input, a drop queues nothing, download works, API 403 for upload/rename/delete); non-member (same not-found as an
unknown KB, API 404); **cancel mid-upload** (1 MB/s throttle through the DevTools protocol so the progress bar is observed,
cancel, no document remains, a new upload works) and retry after a connection reset; **token refresh failure before an
upload** (the session restore returns a nearly expired token, the next refresh answers 503: nothing is sent, no sign-out,
Retry succeeds); drag and drop onto the zone (highlight, queue) and a drop **outside** the zone (default prevented, no
navigation, nothing queued); Arabic RTL layout (mirrored columns, no overflow, Arabic strings and sizes) and German labels
not clipped; axe scans (WCAG 2.0 A and AA rule tags **including colour contrast**, which the jsdom unit tests cannot check) of the
tab with queue errors, with failed rows, the versions dialog and the delete confirmation in en and ar, and of the Viewer
view; no console errors over a full flow; a phone-size smoke test (`@mobile`, Pixel 7). `documents-csp.spec.ts` runs upload
with a visible progress bar, download, versions, rename, delete confirmation and the Arabic switch on the **production
build under the strict CSP** (`support/csp.ts`, shared with `csp.spec.ts`): no CSP violation, no console error, no request to
another origin.

Verified in **Chromium only**. Safari/Firefox are not run. Safari note: the download revokes the object URL right after the
`a[download]` click (`FileSaver`); Chromium (and, per the HTML spec, any browser) starts the download synchronously from the
click, but older Safari versions have been reported to cancel a download whose blob URL is revoked immediately. If a
Safari regression appears, defer the `revokeObjectURL` (for example by a task or 60 s) in `file-saver.ts`; this is not
verified here.

Defects found by these tests and fixed: (1) **upload progress never advanced**: Angular's default HttpClient backend is
`fetch`, which cannot report upload progress, so the bar stayed at 0 until the response arrived; the app now uses
`provideAppHttpClient()` (`withXhr()` + the auth interceptor, `src/app/http-client.providers.ts`, unit test pins the backend);
(2) **a cancelled upload could leave a stale "Uploading" row**: the list refresh right after Cancel ran before the server
noticed the aborted request; the tab now re-reads the list (1.5 s, at most 10 times) while a document is still
`Pending`/`Uploading`.

### Deployed-stack smoke test (project `deployed`)

`e2e/deployed-smoke.spec.ts` runs against the Compose **deploy** stack (nginx `web` container -> API -> SQL Server,
`docs/INFRASTRUCTURE.md` "Deployment") through its single published origin, with **production** settings (rate limits
10 logins/min per client IP, lockout after 5 failures, strict CSP from nginx). It has its own config
`playwright.deployed.config.ts` (project `deployed`, 1 worker, **no retries**, no `webServer`, no global setup;
reports in `playwright-report-deployed/`, `test-results-deployed/`, both git-ignored; tracing is **off** because traces
record the typed admin passwords - never upload these folders as CI artifacts) and is excluded from
`npm run e2e` (`testIgnore` in `playwright.config.ts`).

- Run: `node scripts/deploy-local.mjs up`, then `node scripts/deploy-local.mjs smoke` (from the repo root; reads
  `.env`, passes `E2E_BASE_URL=http://localhost:${WEB_PORT}`, `E2E_ADMIN_EMAIL`, `E2E_ADMIN_PASSWORD` =
  `SEED_ADMIN_PASSWORD` without printing it, runs `npm run e2e:deployed`, propagates the exit code). Directly:
  `npm run e2e:deployed` with those variables set (default URL `http://localhost:8080`).
- Covers: anonymous `/` -> `/login` with CSP (parsed and compared directive by directive), `nosniff`,
  `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY` and no `securitypolicyviolation` events in any flow;
  `/swagger`, `/swagger/index.html`, `/health`, `/health/foo` 404, `/health/live` and `/health/ready` 200, anonymous
  `/api/me` 401; seeded-admin sign-in -> forced `/change-password` -> home; create a knowledge base through the UI,
  see it in the list, sign out; a second browser context signs in with the new password and opens the knowledge base.
- **It changes the seeded admin password, once per stack lifetime.** The generated password is kept only in the
  Playwright process and in the git-ignored `e2e/.auth/deployed-admin.json` (bound to URL + email), never in `.env`
  and never printed. Later runs sign in with it (no forced change); after `deploy-local.mjs reset --yes` it is rejected
  once (401) and the seed flow runs again. If the file is lost after the change, set `E2E_ADMIN_NEW_PASSWORD` or reset
  the stack. `E2E_ADMIN_NEW_PASSWORD` always wins over the saved file, so a stale override makes the run fail (unset it). Each run leaves one knowledge base (`0 Deployed smoke <n>`, newest sorts first).
- **Login budget** (production limit 10/min): first run 3 (seed sign-in, password change, second-context sign-in),
  later runs 2, first run after a reset 4. Three consecutive runs stay under the limit.

## Bundle and budget
Phase 3 Task 1 (self-hosted fonts): initial 555.54 kB raw / 133.71 kB transfer (main 541.09 kB + styles 14.45 kB; before:
549.16 / 132.74 kB with main 540.77 + styles 8.39); the extra 6 kB is the \`@font-face\` rules. No budget warning. Font files
(about 595 kB in \`media/\`, 10 woff2 files; the icon font is 325.5 kB) are not part of the initial budget.

Production build (final-review fix wave): initial 547.61 kB raw / 132.31 kB transfer (main 539.57 kB + styles
8.04 kB). Lazy chunks (raw): 84.60, kb-detail 82.34, 73.85, 73.79, users 49.46, 44.80, settings 24.22, 21.05,
kb-list 11.29, change-password 6.85, login 4.59 kB and smaller ones (20 lazy chunks in total).

Budget (`angular.json`, production): initial `maximumWarning` **600 kB** (was 500 kB), `maximumError` 1 MB;
`npm run build` prints no budget warning. Reason: about 547 kB raw / 132 kB transfer is the baseline for Angular +
Material + Transloco with this shell. Every feature (login, change-password, knowledge bases, admin, settings, error
pages) is already a lazy route; what remains initial is the framework, the router, HTTP/auth core, Transloco and the
eager `Shell` (toolbar, menu, language switcher). A warning that is always on hides real regressions, so the threshold
sits just above the baseline. Revisit when the initial bundle exceeds 600 kB: look first at what entered the main chunk
(`ng build --stats-json`), then consider making more of the shell lazy.

## Fonts and icons (self-hosted, implemented in Phase 3 Task 1, 2026-12-16)
Nothing is loaded from a third party at runtime or at build time (GDPR: no visitor IP to Google; strict CSP; offline/PWA
ready; Arabic glyph coverage). Packages (npm, versions locked in `package-lock.json`), all woff2 only, emitted by the
Angular build into `dist/.../media/` with content hashes; `src/styles/_fonts.scss` declares the `@font-face` rules
(`font-display: swap`, `unicode-range` from fontsource so the browser fetches only the files for characters on screen):

| Package | Used for | Files shipped (raw) | Licence |
|---|---|---|---|
| `@fontsource/roboto` 5.3.1 | Latin text, weights 300/400/500, subsets `latin` + `latin-ext` (German umlauts, accents) | 6 files, 15-22 kB each | SIL OFL 1.1 (package `LICENSE`: "The Roboto Project Authors") |
| `@fontsource/noto-sans-arabic` 5.3.1 | Arabic text, weights 400/500/700, subset `arabic` | 3 files, 49-53 kB each | SIL OFL 1.1 (Noto Project Authors) |
| `@fontsource/material-symbols-outlined` 5.3.13 | icon ligatures (`<mat-icon>menu</mat-icon>`), weight 400, subset `latin` | 1 file, 325.5 kB | SIL OFL 1.1 (Google) |

The OFL permits bundling and redistribution with software (the font must not be sold on its own); the licence texts are
in each package's `LICENSE`; their concatenation is shipped with the app as `public/third-party-font-licenses.txt`
(served at `/third-party-font-licenses.txt`; the CSS-imported fonts are not listed in `3rdpartylicenses.txt`). Why
`@fontsource/material-symbols-outlined` and not the `material-symbols` package (Apache 2.0): the latter ships the full
variable font, 4.0 MB for Outlined alone; the fontsource static `latin` 400 file is 325 kB and carries the whole ligature
set, which is the only part we use. Neither package can be subset to the icons actually used without a font toolchain
(pyftsubset/glyphhanger; not part of this build); the 325 kB file is therefore accepted and recorded (a font
file, not part of the initial JS/CSS budget; the browser downloads it once, hashed file name, cacheable forever). If the icon set
stays small, a custom subset would shrink it to a few kB; revisit when transfer size matters.

Font stack: `Roboto, 'Noto Sans Arabic', system-ui, sans-serif` (`styles.scss`, passed to `mat.theme` as plain and brand
family). Noto Sans Arabic only has Arabic glyphs (its `unicode-range`), so Arabic characters (the `lang=ar` / `dir=rtl` UI)
fall through to it per character while Latin names inside Arabic text stay Roboto; German uses Roboto `latin`/`latin-ext`.
Icons: `MatIconRegistry.setDefaultFontSetClass('material-symbols-outlined', 'mat-ligature-font')` in `provideAppIcons()`
(`core/icons/icons.providers.ts`, an app initializer); the `.material-symbols-outlined` class in `_fonts.scss` selects the
font (`direction: ltr` so ligature names never shape right-to-left).

Build settings (`angular.json`, production): `optimization: { scripts: true, styles: { minify: true, inlineCritical: false },
fonts: false }` - no Beasties inline critical CSS and no inline loader `<script>`, no build-time Google Fonts fetch (the
build works offline). `npm run check:build-csp` (`scripts/check-build-csp.mjs`, self-tested in
`scripts/check-build-csp.test.mjs`, run in the CI `frontend` job after `npm run build`) fails if `dist/.../index.html` has
an inline `<script>`, an inline event handler or an external origin URL, or if the emitted CSS references one.

Add a font weight/subset: add an `@font-face` block in `_fonts.scss` (copy the `unicode-range` from the package's
`unicode.json`), keep woff2 only, record the licence and size here.

**Translation preload.** `provideI18nPreload()` (app initializer in `core/i18n/i18n.providers.ts`) runs
`LanguageService.init()` and waits for `TranslocoService.load(activeLang)` (bounded to 5 s, never errors) before the first
render. Before this, the paginator intl (created with the first KB list) translated before the language file arrived:
dev-server "Missing translation for 'kb.paginator.*'" warnings and a flash of keys. `TranslatedPaginatorIntl` also waits for the file of a newly selected language before translating (a switch emits before
the file is loaded). Unit tests: `AppInitializer_PreloadsActiveLanguage`,
`PaginatorIntl_UsesPreloadedTranslations` (plus a guard test that the warning does occur without the preload).

## Content-Security-Policy (policy decided and verified on the production build; set by the web server in Phase 11)
The production build is CSP-clean (verified by `check:build-csp` and the `@prod` E2E spec):
- **No inline `<script>`** (`inlineCritical: false`); the only script is `<script type="module" src>` (same origin). No
  `eval`/`new Function`, so no `unsafe-eval` and no hashes/nonces are needed for scripts.
- **Inline styles:** Angular Material sets inline `style` attributes at runtime, so `style-src 'self' 'unsafe-inline'` stays
  (nonces with `ngCspNonce` are a possible later hardening step). The emitted CSS is an external file.
- **Fonts:** self-hosted, `font-src 'self'`; no `preconnect` or third-party host anywhere.

Recommended header (this exact string is asserted by `e2e/csp.spec.ts`):
```
Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self';
  img-src 'self' data:; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'
```
plus `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`.

**How the CSP is tested.** `e2e/csp.spec.ts` (tag `@prod`) runs only in the Playwright project `chromium-prod`, against the
**production build**: Playwright runs `npm run build && node scripts/serve-dist.mjs` (static files, SPA fallback, `/api`
and `/health` proxied to the API on the same origin, no security headers of its own; port `E2E_PROD_PORT`, default 4300) and
the spec adds the header itself with `page.route` on the document response (`route.fetch()` + `route.fulfill`), records
`securitypolicyviolation` events in the page and walks sign-in -> KB list -> KB detail -> admin users -> Arabic. A guard test
proves the policy is enforced (an injected inline script is blocked). Why the build and not the dev server: the dev server
(Vite) injects its HMR client and websocket; under the same policy it produced dozens of console errors from `@vite/client`
(failed HMR websocket), so it cannot be asserted clean and would not represent what ships. Other specs in the same file
assert: no request to `fonts.googleapis.com`/`fonts.gstatic.com` or any non-localhost host (only same-origin `.woff2`
font files), icons render as glyphs (computed family is Material Symbols Outlined, the ligature text is about 24 px wide
instead of letters), and Noto Sans Arabic loads for Arabic text (screenshot attached to the test result).
`npm run e2e` runs both projects with one command (it builds first, about 10 s extra); CI runs the same command.

## Dev proxy and why there is no CORS
The API configures no CORS. `proxy.conf.json` makes the dev server forward `/api` and `/health` to
`http://127.0.0.1:5180`, so the browser sees one origin (`http://localhost:4200`). Reasons: the refresh cookie is
`SameSite=Strict` and would not travel cross-site, and CORS with credentials is an extra attack surface. Production
uses the same shape (a reverse proxy serving the static client and `/api` on one origin, Phase 11). The `Secure` cookie
works on `http://localhost` in browsers (localhost is treated as a secure context); curl does not resend it over http,
so pass it by hand (`-H "Cookie: refresh_token=..."`).

## Documents tab (Phase 3 Task 6)
Lives in the knowledge-base detail (tabs: Details, Documents, Members; the tab content is created lazily, role comes
from the loaded KB as an input and is presentation only).

- **List**: title and file name (both in `<bdi>`, truncated with a tooltip, rendered as text so HTML or bidi-override
  names cannot do anything), type chip (from the extension), size (`Intl` unit formatting, locale aware), status chip
  ("Uploaded - awaiting processing" until Phase 4), version, updated date, paginator (10/25/50). Empty, loading and
  error (banner + retry) states; a 404 on an action reloads the list and shows the generic not-found message.
- **Roles**: Viewer sees only download and versions plus a read-only hint. Editor and Owner also get the dropzone, replace
  (new version), rename and delete. Mutating controls are not rendered for a Viewer (absent from the DOM), and a 403 on
  any action sets `denied`, which removes them for editors whose role was lowered. The server is the only authority.
- **Failed first uploads**: a rejected first upload leaves an empty `Failed` document row on the server. Decision: the
  server leaves documents whose only version is `Failed` out of the list (`includeFailed=false`, the default), so
  `totalCount` and the paginator are right. The notice ("N failed uploads are hidden") uses the server's `failedCount`
  (all such entries in the KB, not just the loaded page) and offers a "Show failed uploads" toggle, which reloads from
  page 1 with `includeFailed=true` (the rows can then be deleted; they offer no download or versions). The notice text
  is pluralised per CLDR category with separate keys (`documents.failed.hidden.{zero,one,two,few,many,other}`, same
  for `shown`), chosen with `Intl.PluralRules` for the active language. Auto-cleanup would be a backend change.
- **List refreshes**: after the last row of the last page is deleted the tab steps the page index back and reloads. A
  quiet reload (after an upload settles, a delete, the toggle) that fails keeps the list on screen and shows the action
  error banner instead of the full error panel; only a load that has nothing to show yet uses the panel.
- **Accessibility of the queue**: a polite `role="status"` live region (`upload-live`) announces started, uploaded,
  failed and cancelled uploads; when Cancel, Retry or Dismiss removes the focused button, focus moves to the same
  item's next button, the neighbouring item, the file picker, or the heading. Names put into translated strings or
  `aria-label`s go through `isolate()` (FSI/PDI). While the tab is active a file dropped outside the dropzone is
  swallowed (no navigation to the file); the dropzone ignores `dragleave` into its own children (no flicker) and uses
  an id unique per instance for `aria-describedby`.
- **Memory**: a queue item keeps only name and size once it settles; the `File` is held while queued or uploading, and
  for errors where a retry can help.
- **Upload queue** (`UploadQueue`, provided per tab, so leaving the tab cancels what is running): picker button (real
  `<button>`, `aria-describedby` on the limits text) and drag and drop; several files queue up and go one at a time
  (concurrency 1). Each item shows a determinate `progressbar` (name in the label), Cancel (unsubscribing aborts the
  XHR), Retry (only for errors where a retry can help: network, 429, 5xx) and Dismiss. The extension (pdf/docx/txt),
  empty and 25 MB checks are a client-side convenience; the server re-validates everything. Before each upload
  `AuthService.ensureFreshToken(2 min)` refreshes a nearly expired token (single-flight), so the interceptor never has
  to answer a 401 by re-sending a multipart body (no duplicate upload). The multipart body puts `title` before `file`
  (the server streams the file part).
- **Per-file errors** come from the problem type (and `code`), never from server text: `file-rejected` (`empty`,
  `corrupt`, `malware`, else generic), `payload-too-large`, `unsupported-media-type` (`unsupported_type`,
  `content_mismatch`), duplicate 409 with a "Show the existing document" button that opens its version dialog (there is no
  document detail route). The three problem types also have `errors.*` messages for any other caller.
- **Versions dialog**: list (newest first, "Current" marker, status, size, date), download of any finished version, and
  for editors a picker that closes the dialog with the chosen file, which the tab queues as a replace.
- **Download**: `HttpClient` blob request with the bearer header (no token in any URL), then `FileSaver` (object URL on
  a temporary `a[download]`, revoked right after the click; bidi control characters are stripped from the file name).
  The whole file is held in memory (at most 25 MB). A failed blob request has its error body (a Blob) parsed as problem
  details by the auth interceptor (`parseBlobError`), so `code` and `correlationId` survive.
- **Rename**: dialog, then `PATCH` with `If-Match: "<rowVersion>"` of the list entry. 412 (changed elsewhere) and 428 show
  the same reload banner as the KB edit; nothing is overwritten.
- **Delete**: confirm dialog (Cancel focused), then `DELETE`; the files are purged by the Worker after the grace window.
- Not shown: the uploader. `DocumentDto` has no creator (it would need a backend field and a user join); the audit log has it.
- Stable hooks for E2E: `data-testid` `dropzone`, `choose-files`, `document-row`, `status-chip`, `download`, `versions`, `replace`
  (+ `replace-input`), `rename`, `delete`, `queue-item`, `cancel-upload`, `retry-upload`, `open-existing`, `show-failed`,
  `failed-notice`, `changed-banner`, `reload`, `empty-state`; buttons carry names with the document title in their
  `aria-label`.

## Known limitations
- The CSP header is sent by the nginx `web` container of the Compose `deploy` stack (verified by the deployed smoke test), not by the Angular dev server; on the production build it is checked by the `@prod` E2E spec.
- The Material Symbols font file is the full ligature set (325 kB), not a subset of the icons used (see "Fonts and icons").
- `restoreSession` gives up after 5 s. If the refresh actually succeeded on the server after the client stopped
  waiting, the cookie was rotated but the browser may not have stored the new one (the request was cancelled); the
  next refresh then presents a revoked token, the server treats it as reuse and revokes the family. Cost: one extra
  login, no security impact.
- Sign out while the API is unreachable signs out locally only: the HttpOnly refresh cookie cannot be removed by
  JavaScript and stays valid until it expires (7 days), so reloading the app restores the session. On a shared
  computer, sign out again when online or close the browser profile.
- Arabic and German translations were not reviewed by native speakers; the Material menu in RTL was not visually verified.
- `Retry-After` on 429 is not surfaced (generic message).
- Users cannot leave a knowledge base and admins cannot assign an owner (no server endpoints; planned with Phase 3).
- The UI click-through is automated by the E2E suite (real Chromium, en/de/ar); screen-reader speech itself is only
  approximated (axe scans and accessible-name locators). The manual checklist below stays for visual review.
- D6 (deferred): pressing browser Back while the one-time temporary-password dialog is open changes the route behind
  it; the dialog stays open on purpose (`closeOnNavigation: false`), so the password cannot be lost unseen. Harmless.
- Documents: the list cannot show the uploader (not in the DTO); failed first uploads are excluded server-side (`includeFailed`); downloads are
  buffered in memory; cancelling an upload mid-flight may leave a server-side Failed entry (hidden by default). The immediate object-URL revoke is verified in Chromium only (see "Safari note" under "Documents E2E").
- The deferred per-task review items are listed in `docs/PROJECT_PROGRESS.md`.

## User manual checklist (visual verification)
Start Compose SQL, migrate, run the API, run `npm start` (see `docs/INFRASTRUCTURE.md`), open http://localhost:4200.
1. Login page renders in English; wrong password shows an error; the seeded admin signs in.
2. Forced change: redirected to `/change-password`; typing `/knowledge-bases`, `/admin`, `/settings` in the URL bar returns to it;
   a weak password is rejected client-side; a strong one succeeds and lands on knowledge bases. Reload: still signed in.
3. Create a knowledge base (dialog; Escape/Cancel work, but not while the save is running; a name of only spaces is
   rejected); it appears in the list; open it; edit name/description;
   saving twice from two tabs shows the stale-version (412) message.
4. Members tab: add a user via the picker (type 2+ characters), change a role, remove a member; the last owner cannot be removed.
5. Admin > Users: create a user (temporary password dialog shows once, cannot be dismissed with Escape or backdrop,
   Copy works, and it survives the browser Back button until acknowledged); reset password; deactivate; paging.
6. Language switch en -> de -> ar: text changes, no raw keys (`some.key.name`) visible; in Arabic `html` has `dir="rtl"`,
   toolbar, tables, dialogs, paginator and menus are mirrored, icons with direction (arrows, chevrons) point correctly,
   numbers and dates look right; reload keeps the language.
7. Keyboard only: Tab order is logical, focus is visible, dialogs trap focus and return it to the opener, menus open
   with Enter/Space and close with Escape, no keyboard trap in the shell.
8. Screen reader spot checks (NVDA or VoiceOver) in Arabic and English: form fields have labels and error text is
   announced, the language switcher and nav have names, dialog titles are read on open, the copy button announces its result.
9. Browser devtools: Application > Storage has no token or password; the `refresh_token` cookie is HttpOnly, Secure,
   SameSite=Strict, path `/api/auth`; no console errors.
10. Narrow window (about 360 px): navigation collapses to a menu and tables remain usable.
