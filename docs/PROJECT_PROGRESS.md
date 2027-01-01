# Project Progress

## Current phase
**Phases 1 to 4 are merged to `main` (Phase 4, RAG and grounded answers through the API, merged as 6f089ca). Phase 5 (conversations, streaming, chat UI) is in design. The Phase 3 detail below is kept as history.** Task 1 (self-hosted fonts, CSP-friendly
build, translation preload; plan `docs/superpowers/plans/2026-12-16-phase3-documents.md`). Task 1: Roboto / Noto Sans
Arabic / Material Symbols from npm (OFL), no inline script and no third-party origin in the production build
(`npm run check:build-csp`), icons via `MatIconRegistry`, active language preloaded before first render, new
`e2e/csp.spec.ts` (strict CSP, no external requests, glyph checks) against the production build in the `chromium-prod`
project. Details: ADR 0005 "Implemented", docs/FRONTEND.md "Fonts and icons". Task 2: domain `Document` and
`DocumentVersion` with lifecycle (reviewed clean). Task 3: application ports, options, validation and handlers (upload,
replace version, rename, list, get, download, delete, purge), file-name sanitiser, and the minimal EF mapping plus
migration `AddDocuments` (reviewed). Task 4: local and S3 storage adapters (AWS SDK, tested against an in-process S3 stub, no cloud resource), the streaming `FileInspector` (magic bytes, DOCX zip limits, UTF-8 text, size cap), `DocumentPurgeService` in the Worker, `AddPersistence`/`AddDocumentStorage` registration split, Storage settings in Compose. Task 5: document API (`DocumentsController`: streaming multipart upload and replace, list, details, version download, rename with ETag/If-Match, delete), the full authorization matrix tests, upload safety tests (spoofed, oversize, zero-byte, traversal and RTL names, duplicates, concurrent and aborted uploads, memory bound), RFC 5987 download headers, per-user upload rate limit, `AddDocumentStorage` and `Storage__*` in the API, the API test host, `appsettings.Development.json` and the E2E stack script. Task 6: Angular documents tab (list with status chips, sequential upload queue with progress/cancel/retry and per-file errors from the problem types, drag and drop and picker, versions dialog with authenticated downloads, rename with If-Match/412 handling, delete with confirmation, role-aware controls, hidden-by-default failed first uploads, ar/en/de messages incl. the three new problem types, `ensureFreshToken`), plus the Task 5 minors (rename authorizes before the If-Match precondition, test class order, INFRASTRUCTURE RootPath wording). Task 7: documents E2E (`e2e/documents.spec.ts`, 27 tests, and `e2e/documents-csp.spec.ts` on the production build under the strict CSP; 89 E2E tests in total, all passing), shared `support/files.ts`, `support/documents.ts`, `support/csp.ts`, axe scans with colour contrast in en and ar, docs (FRONTEND.md "Documents E2E", README test table). The E2E found and fixed two product defects: upload progress never advanced (Angular's default `fetch` backend cannot report upload progress; the app now uses the XHR backend, `provideAppHttpClient`) and a cancelled upload could leave a stale "Uploading" row (the tab now re-reads the list while a document is `Pending`/`Uploading`). Safari's immediate object-URL revoke is documented, not verified (Chromium only).
A dependency advisory fix (Microsoft.Extensions.Identity.Core, Microsoft.Bcl.Cryptography) is also on this branch.
Phase 2b below is complete and merged to `main`.

**Containerization (merged to `main`; was branch `feature/containerization`, plan `docs/superpowers/plans/2026-12-16-containerization-and-readme.md`).**
Task 1 done (non-root Dockerfiles for api/worker/web/migrate, nginx same-origin proxy with strict CSP, opt-in trusted
forwarded headers). Task 2 done (2026-12-16): Compose profile `deploy` (db -> migrate -> api + worker -> web; only web
published on 127.0.0.1:8080; read-only, cap-dropped, no-new-privileges containers; internal backend network; volumes
`db-data` and `documents-data`), dev SQL moved to profile `dev` (`docker compose up -d sqlserver` unchanged; stop/reset
now `docker compose --profile dev down [-v]`), `scripts/deploy-local.mjs` (env/up/down/reset/logs/status/smoke) and the
Playwright project `deployed` (`e2e/deployed-smoke.spec.ts`, `npm run e2e:deployed`). Verified locally: fresh `up`,
smoke x3 (idempotent password handling), restart persistence, reset, dev E2E flow. Task 3 done (2026-12-16): CI job
`container-smoke` builds the stack, runs the deployed smoke test, checks the logs for generated secrets and cleans up;
all four CI jobs green on e1a9e13, container job about 2.5 to 3 minutes on a cold runner. Review fixes: the log file is
deleted when a secret is found (so the failure-only artifact cannot publish it) and the diagnostic step has a timeout.
One e2e run failed once and passed on rerun (cause unconfirmed). Task 4 done (2026-12-16): root `README.md` (status,
prerequisites, Compose quick start, development setup, manual and automated testing, configuration, backup/restore,
security, troubleshooting, contributing), ADR 0006, links from INFRASTRUCTURE/FRONTEND, `*.bak` git-ignored. Every
documented command was run on a clean clone of the pushed branch (deploy up/status/reset/down/smoke, backup and restore
in bash and PowerShell, dev path with `dotnet ef`, API and `npm start`, lint, `test:ci`, build, `e2e:stack` + `e2e` 61
passed, `dotnet test` 426 passed). The containerization plan is complete. Docs: INFRASTRUCTURE "Deployment", SECURITY "Deployment hardening", FRONTEND "Deployed-stack smoke test".

Phase 2b (Angular client shell) is complete on branch `phase-2b-angular-shell`, including the Phase 2b hardening
(real-browser defects fixed, full-stack Playwright E2E suite, CI `e2e` job; plan
`docs/superpowers/plans/2026-11-27-phase2b-e2e-and-ui-fixes.md`). **Merged to `main`.** CI on GitHub runs
four jobs (`build-test`, `frontend`, `e2e`, `container-smoke`); see "Phase 2b hardening" below for the first green run.
Phase 2a (backend) and Phase 1 are merged on main as well.

### Phase 2b hardening (2026-11-27)
- Commits: 5c8e63c fix(web): ui defects; bcf0554 / e25f0af E2E harness; 285e7c7 / 6ed5f75 auth, session, i18n/RTL and
  a11y specs; 75a2566 feat(api): configurable auth rate limits; 533c45f / 204505a knowledge base, membership and admin
  specs; 84ddf31 ci: full-stack playwright e2e job; a630dd4 fix(e2e): restore before `dotnet ef` (fresh-clone/CI
  failure); docs: e2e strategy and phase 2b hardening.
- Defects from the real-browser verification fixed, each with a unit test and an E2E regression test: D1 change-password
  hint overlapping the confirm field; D2 faint/missing focus ring; D3 member role select without accessible name; D4
  Latin names/emails not bidi-isolated in Arabic; D5 email inputs RTL in Arabic; D7 sign-out not ending other tabs
  (`BroadcastChannel('erag-auth')`, message carries no secret); D8 gateway 502/503/504 without ProblemDetails shown as
  "Something went wrong" (now the network/unreachable message); A11y-1 toolbar outside a landmark.
- **D6 deferred** (browser Back while the temporary-password dialog is open changes the page behind it; the dialog stays
  by design, harmless) - documented in FRONTEND.md "Known limitations".
- D8 also on the change-password page (final review fix): it now picks the message from the error type
  (`messageKeyFor`), so a gateway 502/503/504 without ProblemDetails shows the network message; unit-tested and covered
  by the E2E test `D8_ChangePassword_GatewayError_ShowsNetworkMessage` (no longer `test.fixme`).
- Configurable auth rate limits (`RateLimit:LoginPermitsPerMinute` default 10, `RateLimit:RefreshPermitsPerMinute`
  default 30, validated; production behaviour unchanged); only the E2E stack raises them (1000/3000) because every client
  of the suite shares one IP.
- E2E suite (`frontend/enterprise-rag-web/e2e`, `@playwright/test` + `@axe-core/playwright`): 56 tests in 8 files
  (smoke 5, auth 7, session 6, i18n-rtl 7, a11y 7, knowledge-bases 9, members 7, admin-users 8); all 56 run (no
  fixme/skip). Local runs: 56 passed (2 workers). CI fails on flaky tests (`failOnFlakyTests`).
- CI: new job `e2e` ("End-to-end (Playwright)") after `build-test` and `frontend`: SQL Server service container,
  `e2e-stack --ci`, readiness wait, `npm run e2e`, artifacts (report, traces, stack log; 3 days - both Playwright artifacts can contain
  traces with the run's generated credentials); `concurrency` cancels superseded non-main runs; fresh database per
  run; no repository secrets (generated + masked; SA password is a CI-only throwaway, see INFRASTRUCTURE.md).
- CI runs: https://github.com/ReemTarek/enterprise-rag-knowledge-assistant/actions/runs/46033634808 (84ddf31): e2e failed
  before the suite - `dotnet ef` NETSDK1004 on a fresh clone (no restore), reproduced locally and fixed in a630dd4;
  https://github.com/ReemTarek/enterprise-rag-knowledge-assistant/actions/runs/46034213586 (a630dd4): build-test,
  frontend and e2e all **success** (e2e job 3 min 20 s: stack ready after ~43 s, suite 77 s, no failed or retried test -
  the test-results artifact stayed empty);
  https://github.com/ReemTarek/enterprise-rag-knowledge-assistant/actions/runs/46037311989 (6282599, final code head
  after the review fixes): build-test, frontend and e2e (56 tests, no `fixme`) all **success**.

### Phase 2b (branch `phase-2b-angular-shell`, `git log --oneline main..HEAD`)
- 99e9794 docs: Phase 2b implementation plan
- a120cb8 feat(web): scaffold Angular 22 app with Material, lint, proxy and CI job
- 844fcf2 fix(web): run guard self-test as part of lint
- 38180de feat(web): runtime i18n with Arabic RTL, English and German
- c39377a feat(web): auth store, api client and refresh interceptor
- 456b5f7 feat(web): shell, routing, guards, login and forced password change
- 9cff1e8 fix(web): align client password policy with server; pin must-change on the real router
- f85f78a feat(web): knowledge bases and membership UI
- 4e8d3f9 feat(web): admin user management
- d06b115 fix(web): pin non-dismissable temp-password dialog in tests; keep it open across navigation
- 2b1c17f docs: phase 2b complete (pending review)
- Final-review fix wave:
  - db6b6cb fix(web): refresh-failure policy, logout race and timeout (I1, I2, I8)
  - 3ada4e1 fix(web): members 403 handling, create dialog, user picker, paginator leak, dialogs (I3, I4, I5, M1, M4)
  - a5921e8 chore(web): bundle budget, engines, conflict wording, problem-type drift check (I6, M7, M2, I9 test)
  - docs: record CSP/fonts decision and correct frontend docs (I7, I9; this commit: FRONTEND.md, ADR 0005, SECURITY.md,
    this file)

Fixed in the final-review wave (moved from known issues):
- I1 only a refresh rejected with 400/401/403 ends the session; network/429/5xx keep it, all queued requests fail with
  the refresh's ApiError, the next 401 refreshes again (was T3 item 1).
- I2 `AuthStore` session generation (bumped by `clear()`); a token arriving after logout is dropped (no re-sign-in, no
  retry); `logout()` clears synchronously, detaches the in-flight refresh, revokes best effort with a 5 s timeout; the
  shell navigates at once (was T3 item 3, T4 "logout has no timeout").
- I3 members tab: 403/404 on add/change/remove makes the detail page re-read the KB (demoted owner loses the controls,
  vanished KB becomes Not Found); change/remove 404 shows the generic not-found text; unused `kb.members.notAMember`
  removed (was T5 item 3).
- I4 KB create dialog: `notBlank` name (shared validator, also on the KB edit form), `disableClose` + disabled Cancel
  while pending (was T5 item 6).
- I5 user picker: a short query cancels the in-flight search; failed searches show `userPicker.error` (was T5 item 2).
- I6 initial warning budget 600 kB with the reason in FRONTEND.md "Bundle and budget"; no build warning (was T5 item 1).
- I7 decision recorded (ADR 0005, FRONTEND.md): self-host fonts, drop the inline loader script - implemented in Phase 3 Task 1.
- I8 tests: `RestoreSession_MustChange_SetsFlag` and real-router `MustChange_AfterRestoreSession_LandsOnChangePassword`.
- I9 docs corrected (locale data registration, guard wording, guard test counts, PROBLEM_TYPES drift check now reads
  `ProblemTypes.cs` via `scripts/problem-types-sync.test.mjs`).
- M1 `TranslatedPaginatorIntl` unsubscribes on host destroy (was T5 item 10); M2 neutral `errors.conflict` text (en/de/ar);
  M4 create-user and create-KB dialogs use `closeOnNavigation: false`; M7 `engines.node` in package.json (was T1).

Verification after the fix wave (2026-11-23, real runs):
- `npm run lint`: passes (ng lint clean; unsafe-code guard OK; `test:guard` 12/12 = 6 guard + 4 parity + 2 problem-type
  drift; i18n parity OK).
- `npm run test:ci`: 29 files, 232 tests, all pass.
- `npm run build` (production): succeeds with **no budget warning**; initial 547.61 kB raw / 132.31 kB transfer (main
  539.57 kB + styles 8.04 kB), 20 lazy chunks.
- `npm ci` on Node 26.13.1 with the new `engines` field: no EBADENGINE.

Earlier verification (2026-11-23, real runs, HEAD d06b115 plus docs):
- `npm run lint`: passes (ng lint clean; unsafe-code guard OK; guard self-test 10/10; i18n parity OK).
- `npm run test:ci`: 28 files, 200 tests, all pass.
- `npm run build` (production): succeeds with one warning - initial bundle 546.99 kB raw / 132.24 kB transfer vs the
  500 kB warning budget (error budget 1 MB). Budgets unchanged. Lazy chunks 1.2-84.6 kB raw (20 chunks).
- `npm audit --omit=dev --audit-level=high`: 0 vulnerabilities.
- End-to-end through the dev proxy (Compose SQL, migrations, Release API on 5180, `npm start` on 4200, curl against
  http://localhost:4200): `GET /` 200 with `<app-root>`; `/assets/i18n/{ar,en,de}.json` 200 JSON; `/health/ready` 200;
  login of the seeded admin 200 with `accessToken`, `mustChangePassword:true` and
  `Set-Cookie: refresh_token=...; path=/api/auth; secure; samesite=strict; httponly`; `GET /api/knowledge-bases` 403
  `.../problems/password-change-required`; `POST /api/auth/password` 204; same bearer `GET /api/knowledge-bases` 200;
  `POST /api/knowledge-bases` 201 with `ETag`; `GET /api/admin/users` 200. Processes stopped, `docker compose down -v`,
  throwaway `.env` deleted.
- **UI click-through (login -> forced change -> create KB -> members -> admin -> language switch incl. RTL) was NOT
  performed**: no browser-automation tool was available. The manual checklist is in `docs/FRONTEND.md`; the user must
  confirm it.
- CSP finding: the production `index.html` contains one inline script (critical-CSS loader), inline styles and Google
  Fonts loaded from fonts.gstatic.com; decision recorded (self-host fonts, `inlineCritical: false`; first task of
  Phase 3), CSP header plan in `docs/FRONTEND.md` (applied in Phase 11). No `eval` in the build.
- Rough scan of `src`: no TODO/FIXME; one `console.error` (bootstrap failure in `main.ts`); no hard-coded English UI strings found.

Phase 2b decisions: ADR 0005 (Angular 22 zoneless + Material + Vitest; in-memory access token + HttpOnly refresh cookie,
single-flight refresh; Transloco runtime i18n; same-origin dev proxy/no CORS; returnUrl sanitising; ApiError mapping by
problem type; one-time temporary-password dialog).

Phase 2a note (history): the section below describes Phase 2a, which is merged.

## Completed milestones
Phase 1 (from main @ f3df10c): toolchain and docs scaffold, solution skeleton, architecture tests, Domain base types,
validated options, EF Core context/audit/soft delete, Serilog/correlation id/ProblemDetails, health checks, Compose SQL
Server and CI. Final Phase 1 test count was 76.

Phase 2a (branch `phase-2-identity-kb`, `git log --oneline main..HEAD`):
- aaab09c docs: Phase 2a implementation plan
- 76104bb feat(domain): users, refresh tokens, knowledge bases
- 34ba77c fix(domain): ChangeMemberRole with unchanged role is a no-op
- 51cfe5d feat(application): auth, user admin and knowledge-base use cases
- 8afb650 fix(application): treat refresh-rotation conflict as token reuse
- 1a3f7de feat(infra): identity and knowledge-base persistence, jwt, seed
- 10089a2 feat(application): session-preserving password change, current-user query
- 9c2d6eb feat(api): authentication endpoints, jwt bearer, rate limiting
- c994b32 fix(api): move password change under /api/auth, anonymous logout, role check from SQL
- 5d1dd45 feat(api): admin user management and user directory
- f360295 feat(api): knowledge bases, membership and authorization matrix
- e80c42f test: enforce controllers exist and handlers sealed
- f58691b docs: phase 2a complete (pending review)
- Final-review fix wave:
  - f812610 fix(api): enforce must-change-password server-side (C1)
  - c1fda03 fix: membership race 409, stale If-Match, paging overflow, password oracle, seed gate (I1-I4)
  - e310771 fix(api): error contract, enum strictness, token no-store, password length (M1-M4)
  - docs: phase 2a final-review fixes (this file, SECURITY, API_DESIGN, INFRASTRUCTURE, ADR 0004)

Fixed in the final-review wave (moved from known issues):
- C1 `mustChangePassword` enforced server-side: SQL-derived server claim, requirement on default/fallback/AdminOnly
  policies, allowlist `POST /api/auth/password` + `GET /api/me`, 403 `.../problems/password-change-required`; same
  token works after the change; admin reset blocks existing tokens immediately.
- I1 lost race without If-Match is 409 (only client-supplied row versions give 412); stale If-Match with an unchanged
  body is 412 (compared before saving).
- I2 huge `?page=` returns 200 with an empty page (page clamped, skip computed in long).
- I3 `POST /api/auth/password` rate limited with login (10/min/IP); wrong current passwords count towards lockout.
- I4 seed: no pending-migration gate; tolerates only SQL 207/208 and connectivity failures; otherwise an empty Users
  table without Seed config fails startup.
- `IAppDbContext.SaveChangesAsync` documents that a conflict detaches all tracked entities.
- M1 error contract (`type`, `title`, `status`, `traceId`, `correlationId` on every ProblemDetails); M2 integer enums
  rejected; M3 `no-store` on token responses and dead refresh cookie deleted on a failed refresh; M4 128-char password
  maximum (change, login, seed). Also closes earlier deferrals: dead cookie after failed refresh and ChangePassword not
  rate limited (T4), seed pending-migration gate and port doc (T3), membership 412 race, paging overflow and the
  stale-unchanged test (T6), integer `globalRole` HTTP test (T5).

## Status
Verification after the final-review fix wave, 2026-11-21 (Release):
- `dotnet build EnterpriseRag.sln -c Release`: 0 warnings, 0 errors.
- `dotnet test EnterpriseRag.sln -c Release`: all pass - Domain 16, Application 101, Architecture 38, Infrastructure 56,
  API.IntegrationTests 190 (401 tests, 0 failures). The API suite takes about 3.3 minutes (Testcontainers).
- The end-to-end run below predates the fix wave (it was done on f58691b) and was not repeated. With C1 the seeded
  admin must now change its password before any admin call.

Earlier verification (f58691b): 362 tests (Domain 16, Application 90, Architecture 38, Infrastructure 50, API 168).
- End-to-end against the Compose SQL Server (Release API on 127.0.0.1:5187, migrations applied with the documented
  `dotnet ef` command): seeded admin login 200; admin created two users (201, temporary password returned once);
  first login `mustChangePassword: true`, password change 204, re-login `mustChangePassword: false`; user B created a
  knowledge base (201, Owner); user C got 404 on it, identical 404 body to a random GUID (apart from correlationId and
  traceId); the global admin (non-member) got 404; B added C as Viewer: C GET 200, C PUT 403; B removed C: C GET 404
  immediately with the same access token; PUT without If-Match 428; unauthenticated `/api/me` 401;
  `/health/ready` 200. API stopped, `docker compose down -v` run, throwaway `.env` deleted.
- Note: run the API from its project directory (`dotnet run --project ...` does this); starting the dll from another
  working directory does not find appsettings.json and fails options validation.

## Decisions
- ADRs 0001 Onion architecture, 0002 Ollama provider, 0003 .NET 11 / Node 26 toolchain,
  0004 authentication and authorization (domain-owned User + Identity `PasswordHasher<T>` only, JWT + rotating refresh cookie,
  404-for-non-members, no admin back door), 0005 Angular client (auth, i18n), 0006 containerized local deployment.
- Request-shape errors (400/428) are evaluated before resource resolution.
- Password change is `POST /api/auth/password` (needs the `Path=/api/auth` refresh cookie to keep the current session).
- Logout is anonymous (refresh cookie is the credential).
- The role claim is re-checked against SQL (active, not deleted, same role) on every authenticated request.
- Stale or malformed knowledge-base rowversion: 412 (`ConcurrencyConflictException`); `If-Match` is required (428 when absent).
- Removing/demoting the last owner: 409. `ConflictException` = 409 generically; `ConcurrencyConflictException` is a subclass mapped to 412.
  Only a failed client precondition (If-Match) is 412; a lost race without If-Match is 409.
- `mustChangePassword` is enforced server-side, deny-by-default (ADR 0004): requirement on default/fallback/AdminOnly,
  opt-out `[AllowWhilePasswordChangeRequired]` on `POST /api/auth/password` and `GET /api/me` only.
- Every ProblemDetails carries a stable `type` (`https://enterprise-rag.local/problems/<kind>`); enums bind from strings only.
- Phase 1 rulings still apply: Worker has no database until Phase 6; global soft-delete filter by convention; Serilog.AspNetCore
  pinned to 10.0.0 and Swashbuckle to 11.0.0 (Smart App Control history); `Ai:Ollama:EmbeddingDimensions` is 1024 since Phase 4 Task 2 (`bge-m3`, ADR 0002). Phase 4 Task 3: Qdrant `v1.20.4-unprivileged` in Compose (dev `qdrant` on 127.0.0.1:6333, deploy `vectordb` unpublished) and `IVectorStore`/`QdrantVectorStore` (REST, contract-tested against the in-memory fake and a real container). Phase 4 Task 4: `IndexConfiguration` (Building/Active/Retired, one collection per model and dimensions), `DocumentChunk` metadata, `IndexConfigurationService` (`GetActiveAsync` refuses with `IndexMismatchException` on any model or dimension change), migration `AddIndexConfigurationAndChunks`. Phase 4 Task 5: text extraction (`IDocumentProcessor`: PdfPig 0.1.16 PDF, bounded-zip + XmlReader DOCX, UTF-8 TXT), Arabic-safe `TextNormalizer`, token-aware `Chunker`, `Ingestion` options, `AddDocumentExtraction`; Arabic PDFs extract in visual order and lose some dotted letters (see SECURITY.md "Text extraction").

## Important file locations
- Spec: docs/superpowers/specs/2026-11-18-enterprise-rag-design.md
- Plans: docs/superpowers/plans/ (Phase 1, Phase 2a)
- ADRs: docs/ARCHITECTURE_DECISIONS/
- Docs: ARCHITECTURE, INFRASTRUCTURE, SECURITY, API_DESIGN, DOMAIN_MODEL, DATABASE_DESIGN, IMPLEMENTATION_ROADMAP (all in docs/)
- Solution: EnterpriseRag.sln; src/EnterpriseRag.*; tests/EnterpriseRag.*
- Compose: docker-compose.yml (profiles dev, deploy; + .env.example); deploy helper: scripts/deploy-local.mjs; CI: .github/workflows/ci.yml
- Migrations: src/EnterpriseRag.Infrastructure/Persistence/Migrations

## Pending work
- Phase 2b merge approval (final review, its fix wave and the hardening plan are done; CI green with backend, frontend
  and e2e jobs; Phase 2a is merged). Gate: the user's merge decision.
- Done (Phase 3 Task 1): fonts self-hosted, inline loader script removed (ADR 0005 "Implemented"). Still open before any
  non-dev deployment: send the CSP header from the web server (Phase 11).

Plan items for Phase 2b/3 (from the final review):
- I6: a knowledge base whose owners are all deactivated is unmanageable (no admin back door). Decide: an admin
  "assign owner" action that grants no content access, or user reactivation (admins can only deactivate today).
- M9: members cannot leave a knowledge base (`DELETE .../members/{self}` requires Owner). Add a self-leave in 2b/3.
- 2b frontend: no CORS is configured; the Angular dev server must proxy `/api` (same origin), or CORS with
  credentials must be added deliberately. The `Secure` refresh cookie needs HTTPS or localhost.
- 2b frontend: handle 403 `.../problems/password-change-required` by routing to the change-password screen.

## Known issues
Phase 2b (client; deferred minor findings from per-task reviews, grouped by task):
- Overall: the UI click-through is now automated by the E2E suite (screen-reader speech is approximated by axe and
  accessible-name locators, not verified); D6 deferred; Arabic and
  German texts have no native-speaker review; `Retry-After` is not surfaced (generic 429 text); leaving a knowledge base
  and admin assign-owner do not exist server-side (I6, M9 above; plan with Phase 3); CSP header not yet sent by a
  server (fonts self-hosted since Phase 3 Task 1); sign-out while the API is unreachable leaves the refresh
  cookie valid until expiry (documented in FRONTEND.md "Known limitations").
- T1: make strict/strictTemplates explicit in tsconfig; stale .vscode/launch.json ng-test entry
  (Karma); comment on guard false positives; doc stray blank line / "Node 26 used locally"; index.html default title.
- T2: i18n loader URL absolute (/assets/...) ignores base href; init() ignores navigator.languages; no missingHandler (key echo);
  item lacks dir; angular.json reformat churn; storage-failure test does not assert fallback language; Material menu RTL not
  visually verified.
- T3 (items 1 and 3 fixed in the final-review wave): (2) restoreSession timeout can orphan a rotated cookie (documented;
  costs one extra login); (4) returnUrl sanitising (done in T4 login; keep verified); (5) drop ApiError.problem.detail
  when status >= 500; (6) untested "already on /change-password" branch; (7) weak AuthStore_DoesNotExposeToken test;
  (8) NO_BEARER exact-path matching (trailing slash).
- T4: change-password/login success can stick when sanitised returnUrl equals the current URL; settings link carries no
  returnUrl; compact nav menu loses active marker and name block in role=menu; cross-field errors not tied via aria-describedby
  and no focus to first invalid field; authGuard only on parent canActivate (add canActivateChild);
  static index.html English title; 429 text generic; no shared loading component.
- T5 (items 1, 2, 3, 6, 10 fixed in the final-review wave): (4) late responses can apply to the
  wrong KB when :id changes (cancel/switchMap; reset() does not clear correlationId); (5) page-size change does not reset to
  page 1, paginator destroyed on every page change (focus loss), no aria-busy, empty state shows "0 of 0" paginator;
  (7) no confirm or specific UX for self-demotion/self-removal; (8) no explanation for non-owners on the detail page;
  (9) locale data registered by side-effect imports in lazy chunks only (documented rule in FRONTEND.md; a future DatePipe
  elsewhere must import it); (11) component specs lack httpMock.verify(), mid-edit refreshAfterMembership untested, 428
  banner text unasserted; (12) unused keys kb.list.open, kb.detail.updated.
- T6: focus loss after paging/reload (use overlay progress + aria-busy); page-size change does not reset to page 1; expired
  lockout dates still shown; displayName maxLength on untrimmed value; focus not moved to email on 409; row-action errors hide
  the correlation id; reset-password offered on own row; create result object retains temporaryPassword (delete after
  hand-off); tests leak navigator.clipboard/documentElement.dir overrides; orphan keys title.admin/admin.title; copy status not
  re-announced.

Environment:
- CI runs on GitHub (backend, frontend and e2e jobs green); GitHub warns that actions/*@v4 target the deprecated Node 20
  runtime (forced to Node 24) - bump the action versions in a later chore.
- Some package versions are pinned lower than latest because of the earlier Smart App Control block (now disabled).
- docs/INFRASTRUCTURE.md shows the database password inline in example commands.

Deferred Phase 1 findings (unchanged):
- T3: no Domain/Application referenced-assemblies check; rule context missing from failure messages.
- T4: "Twice" soft-delete test does not assert DeletedAt unchanged; Id public setter.
- T5: SectionName consts on options ("AI" vs "Ai"); missing options tests (TimeoutSeconds<=0, empty models, absent Database section).
- T6: sync SaveChanges untested.
- T7: assorted test naming/coverage nits; no Serilog bootstrap logger; no comment on version pins; no Swagger-in-Development test.
- T8: readiness check has no explicit timeout (~15 s when the DB is down); "ready" tag literal duplicated; each HealthTests instance starts its own container.
- T9: double runs on push + PR; bare `dotnet restore/test` (timeout-minutes on the frontend/e2e jobs and a
  `concurrency` group were added in Phase 2b hardening).

Known issues from the Phase 2a final review (deferred, documented in SECURITY.md):
- I5: lost update on the failed-login counter under concurrency - Phase 11. Do NOT add a rowversion to `User` (it
  creates an existence/timing oracle); the fix is an atomic `UPDATE ... SET FailedLoginCount = FailedLoginCount + 1`.
- M5: audit is written after commit; a failed audit write returns 500 after the change committed (for CreateUser the
  one-time temporary password is lost; recovery = admin reset).
- M6: `RevokeFamily` filters on `FamilyId` only (no `UserId` guard); expired refresh tokens are never purged - Phase 6
  (Worker cleanup job).
- M7: the seed password is only length-checked (no complexity policy) and the seed email is not format-validated.
- M8: after a user-initiated password change, other sessions' access tokens stay valid for up to 15 minutes.
- M11: Serilog request logging records query strings, including user-directory search terms.
- JWT signing-key rotation is not supported (single key).
- DEFER (ledger, brief): no `WWW-Authenticate` on credential-failure 401s (by design); DB check also runs on anonymous
  endpoints with a stale Bearer header; DB outage in `OnTokenValidated` likely 500 not 503; null-IP rate-limit bucket;
  proxy-aware client IP (Phase 11); every unique violation maps to 409; `SuccessRehashNeeded` not surfaced; audit
  in its own context; audit append-only enforced in EF only (DB-level in Phase 10); member list shows emails to
  Viewers (product decision); 499 has no body; API test suite duration.

Deferred Phase 2a findings (from per-task reviews; items fixed in the final wave removed):
- T1 (Domain): lockout edge cases (`maxAttempts <= 0` unguarded); missing tests for UTC-kind, non-member and PermissionVersion cases.
- T2 (Application): reuse audit is noisy for non-rotated revoked tokens; the wrong-password path saves once more than needed (timing);
  weak email validation.
- T3 (Infrastructure): every unique violation maps to 409; seed email not format-validated; `SuccessRehashNeeded` not surfaced;
  AuditLogger uses a separate context/connection.
- T4 (API auth): the DB check also runs on anonymous endpoints when a stale Bearer header is sent; `WWW-Authenticate` not sent on
  credential-failure 401s (documented as intended); null-IP rate-limit bucket; a DB outage inside `OnTokenValidated` likely yields 500.
- T5 (admin API): no HTTP test for an unknown role string; the log-sink test does not assert request logging of the POSTs.
- T6 (knowledge bases): the member list exposes all members' emails to Viewers (product decision to confirm); the API test suite
  takes about 3.3 minutes.

Phase 3 (documents; deferred from the Task 3 review, follow-ups for access-before-validation, version cap, missing-object
download and Processing->Deleting are done):
- A failed first upload leaves an empty `Failed` document row (no current version).
- The purge ignores documents of soft-deleted knowledge bases and `Failed` versions whose compensating delete failed; add
  an orphan sweep later.
- Delete and Replace have no `If-Match` by design.
- Task 4 review fixes: the Compose worker now gets Database/Storage settings and `deploy-local.mjs up` fails (and `smoke`/CI
  with it) if the worker is not running or restarts within a short settle window; DOCX sniff errors (encrypted entry, unknown
  method, truncated deflate, IO/EOF) map to `corrupt`; the zip ratio rule now applies only to entries of at least 1 MiB (a
  tiny repetitive XML part is no longer a false positive) while `CompressedLength == 0` with content stays `corrupt`;
  zip64 markers, a central directory over 1 MiB and an EOCD count that disagrees with the real directory are `corrupt`.
- Phase 4 must parse in a sandbox with limits; the real inflated-byte cap (`ZipEntryReader`) and the spool-file sweep are done
  (Phase 4 Task 1).
- Task 5/6: rejected first uploads leave an empty `Failed` document entry; the list endpoint excludes them unless `includeFailed=true` and returns `failedCount` for the notice (review follow-up), the UI has a toggle and can delete them; auto-cleanup server side is still open. The documents list has no uploader column (DocumentDto lacks it). Request timeouts for slow uploads rely on Kestrel defaults (minimum data rate 240 B/s). The multipart body is not described as a form schema in the OpenAPI document. Authentication now runs before the rate limiter (needed for the per-user upload limit).
- Phase 4 Task 6 (Worker indexing pipeline): `SqlIngestionQueue` claim (attempt counted and saved before parsing), `IndexDocumentVersionHandler`, `IngestionService` with backoff retry, heartbeat and stale sweep; `errorCode`/`warningCode` in `DocumentDto`; Worker gets an `egress` network, Qdrant/Ollama settings, a heartbeat health check and a 1g memory limit. The Arabic-PDF quality warning was implemented (one nullable column, no extra schema churn), not deferred. Known limits: with defaults a transient outage is tolerated for about 1.5 minutes (30 s, 60 s backoff, `MaxAttempts` 3) and there is no manual retry API yet; orphan active vectors after a crash between marking and cleanup are invisible and removed by a later run or Task 7 reconciliation.
- Task 6 review follow-ups (done): server-side `includeFailed` exclusion plus `failedCount`; page step-back after deleting the last row; quiet reload failures keep the list; polite live region and focus restore for the upload queue; `File` released after an item settles; browser-navigation guard for files dropped outside the dropzone, no dragleave flicker, unique `aria-describedby`; `isolate()` for names in labels and bidi stripping in the download name; Blob error bodies parsed as problem details; plural keys for the failed-uploads notice in en/de/ar.
- Test infrastructure (found while looking at the flaky backend CI test step): allocation-bound tests used process-wide `GC.GetTotalAllocatedBytes` while other test classes ran in parallel (now serial collections with `DisableParallelization`); `dotnet test` starts the Infrastructure and API test projects at the same time, i.e. two SQL Server containers at once; `FakeS3Server` could lose its probed free port (now retried).
- Task 4: the S3 adapter has only run against an in-process stub (optional `Category=S3` smoke test needs a real endpoint);
  PDFs are accepted on magic bytes alone and there is no antivirus
  (docs/SECURITY.md "Document files"); the Worker has no health endpoint;
  the API registers `AddDocumentStorage` since Task 5.

Carried into Phase 4 (from the Phase 3 ledger):
- Stuck `Uploading`/`Pending` versions (abandoned uploads, a crash) have no janitor: the purge handler should fail them and then purge; `CurrentVersionId` can dangle if the current version later fails.
- Parse DOCX/PDF in a sandbox with limits (the real inflated-byte cap `ZipEntryReader` and the `rag-*.tmp` sweep are done, Phase 4 Task 1); PDFs are accepted on magic bytes only and there is no antivirus.
- Orphan sweep: documents of soft-deleted knowledge bases and `Failed` versions whose compensating delete failed; server-side auto-cleanup of the empty `Failed` entry a rejected first upload leaves.
- Domain mutators ignore soft deletion (Application guards it); `CreatedBy` is redundant with the interceptor; the document list has no uploader column (not in the DTO).
- Delete and Replace have no `If-Match` by design; request timeouts for slow uploads rely on Kestrel defaults; the multipart body is not in the OpenAPI schema.
- Task 1 minors: Playwright starts the dev server and the production build in parallel; `check-build-csp` regex matches `data-src`; Roboto 700 is synthesised.
- Not verified: the object-URL revoke in Safari/Firefox (E2E is Chromium only); S3 only against the in-process stub; native-speaker review of Arabic/German.

## Failing tests/outstanding validation
- None failing; no skipped or fixme E2E tests. Embedding model choice and score threshold were measured in Phase 4 Task 10 on a 44-question smoke set (not a benchmark). Not yet validated: native-speaker review of Arabic/German; real-document quality (scans, long tables).

## Next task
0. Containerization: merged to `main` (done; README is the entry point).
1. Phase 2b: merged to `main` (done).
2. Phase 3: Tasks 1-7 done, pending the merge decision (leave-KB and admin assign-owner still to plan). Next: Phase 4.
- Phase 4 Task 7 (index lifecycle): purge removes vectors (all non-Retired collections) and chunk rows before objects and rows, also for knowledge bases soft-deleted past the grace window; `ReconcileVectorsHandler` repairs orphan/duplicate-active vectors after sweeps and outages; `RebuildIndexHandler` rebuilds the index for a model/dimension change or a lost collection (queries and ingests refused meanwhile). Task 6 follow-ups: retryable database failures (`database_unavailable`), `duplicate_content` terminal code so duplicate retries cannot starve the queue, ClaimTimeout validation, heartbeat wording.
- Phase 4 Task 8 (retrieval, application layer): `RetrievalService` (access from `IAccessPolicy`, stored collection via `GetActiveAsync`, server-side KB + active filter, over-fetch, SQL re-validation of every hit, cut to TopK), `PromptBuilder` (`answer-v1`, per-request delimiter token, question alone in the user message), `QuestionLanguage`, `AnswerQuestionHandler` (insufficient path without a chat call, invalid markers stripped, no valid citation = insufficient, audit with ids and counts). Task 7 follow-ups: a vanished source no longer blocks a rebuild (flagged `Failed`, audited, skipped), retired collections are deleted by reconcile whatever their age, API host DI validated in Development (indexing handlers moved to the Worker host). The answer endpoint, 503 mappings and rate limit are Task 9.
- Phase 4 Task 9 (answer endpoint): `POST /api/knowledge-bases/{id}/answer` (Viewer and above; non-members, admins who are not members and missing or deleted knowledge bases get the identical 404 before the body is validated; JSON only, 32 KiB, `Cache-Control: no-store`), per-user rate limit `RateLimit:AnswerPermitsPerMinute` (10/min, partition = user id), 503 problems with a stable `code` only for dependency failures, a full chat queue (`Retry-After: 5`) and an index mismatch, `GET /api/admin/dependencies` (admin only; Ollama and Qdrant: name, status, stable code; cached 5 s; never part of readiness; the anonymous `/health/dependencies` of the first version was replaced because the proxy never exposed it), API registrations (`AddOllamaAi`, `AddQdrantVectorStore`, `AddAnswering`; never `AddIndexing`), Compose (api -> vectordb started, `Qdrant__BaseUrl`, Ollama through `host.docker.internal` on `egress`, same embedding settings as the worker). Task 8 follow-ups: Unicode-digit citation markers no longer crash (Arabic-Indic, Persian and fullwidth digits map to ASCII), `Rag:MaxAnswerTokens` (700, sent as `num_predict`) and a lower default context budget (3000 estimated tokens), the Worker no longer registers the API-only auth handlers (it could not start under Development container validation). Honest limits: there is no ask UI yet (curl only, see README), answers need Ollama with `bge-m3` and `qwen3:8b` pulled, indexing happens in the Worker, and retrieval/answer quality, the threshold and the model citation compliance were measured in Task 10 (default stays 0.45; 0.50 evaluated as a stricter option).
- Phase 4 Task 10 (evaluation, hardening, docs): Task 9 follow-ups (nginx `/api/` timeout 330 s above the API worst case of 300 s with a test; `ToString()` redaction of question/answer DTOs so even Trace-level MVC logs do not leak text; anonymous `/health/dependencies` replaced by the admin-only `GET /api/admin/dependencies`, because the proxy never exposed the health route; Ollama 4xx and malformed replies are 503 with stable codes; `RateLimit:WindowSeconds`; dependency-probe cache and rate-limit tests made deterministic). Golden set: 44 questions (ar/de/en, unanswerable, second page, cross-language, injection, second knowledge base) over 12 synthetic documents committed as TXT, DOCX and PDF (Arabic PDF set with Almarai because PdfPig loses dotted letters of Noto Sans Arabic). Opt-in harness (`RAG_EVAL=1`) through the real pipeline with real SQL Server, Qdrant and Ollama; access matrix on real SQL and real Qdrant (9 tests). Result: `bge-m3` kept (hit@5 0.97 vs 0.81 for `nomic-embed-text`, on single-chunk documents; the 150/25 run is the more telling one), `Rag:ScoreThreshold` stays **0.45** (the sweep favoured 0.50, documented as a stricter option, see the results), `MaxContextTokens` stays 3000 (corpus cannot separate it from 4000). New docs: RAG_PIPELINE.md, AI_PROVIDER.md, evaluation/2026-12-phase4-results.md; ADR 0002 updated. CI: Testcontainers images pre-pulled, backend tests run with `-m:1`.
- Phase 4 known limits (honest list): 44 questions on a synthetic corpus is a smoke test; 2 of 12 unanswerable Arabic questions still got a cited "no information" reply; the evaluated 0.50 threshold would sit 0.03 under the lowest answerable top-1 score (hence default 0.45); the injection check is one static paragraph (0 echoes is narrow); deleted content survives until reconcile (10 min) / purge (60 min) and is not an erasure guarantee; Arabic PDFs from some producers lose dotted letters; PdfPig is not sandboxed; one Worker assumed; no manual retry API; no chat UI until Phase 5; a model change means downtime for answers during the rebuild; the API container is on the `egress` network to reach Ollama (cannot be limited to one destination by Docker); optional `Retry-After` on `index_mismatch` not implemented.
- Phase 4 deployed-stack check (2026-12-29, once, by hand, throwaway Compose project with its own images and volumes, torn down afterwards): through the nginx proxy an admin uploaded a TXT and two PDFs (one Arabic); the Worker indexed all three in about 6 s with the real Ollama (`bge-m3`); an English and an Arabic question each returned a cited answer, an off-topic question returned `insufficientInformation: true`; `GET /api/admin/dependencies` returned 401 anonymously and 200 for the admin (Ollama and Qdrant `Healthy`), the old anonymous `/health/dependencies` is 404 at the proxy; after deleting a document its question no longer cited it at once (SQL) and the Worker reconcile pass removed its vector from Qdrant at its next run (3 -> 2 points, about 10 minutes after the delete). Not covered by this check: a model-change rebuild in the deployed stack, a second Worker, long documents.
