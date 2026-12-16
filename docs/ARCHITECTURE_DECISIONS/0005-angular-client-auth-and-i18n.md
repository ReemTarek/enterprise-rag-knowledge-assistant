# 0005 Angular client: stack, authentication and i18n

Status: accepted (Phase 2b)

## Context
Phase 2b adds the browser client for the Phase 2a API (ADR 0004: JWT access token, rotating `HttpOnly` refresh cookie,
server-enforced must-change-password, no CORS). The spec requires Arabic, English and German with RTL, and the security
design forbids tokens in web storage.

## Decision
- **Angular 22 (standalone, zoneless, signals), Angular Material, Vitest.** Zoneless matches the current Angular
  default and keeps change detection explicit; Material gives accessible components (dialogs, tables, menus, paginator)
  with RTL support; Vitest (the CLI default runner) with jsdom runs headless in CI. Library versions were taken as
  published; no `--force` or `--legacy-peer-deps` was needed.
- **Access token in memory, refresh through the HttpOnly cookie, single-flight refresh.** The token is a private field of
  `AuthStore` with no signal or storage; a reload restores the session through `POST /api/auth/refresh` at startup. The
  interceptor refreshes once on 401 and retries once; concurrent 401s share one refresh (important because refresh
  tokens rotate and reuse revokes the family). Only a refresh rejected with 400/401/403 ends the session; network
  errors, 429 and 5xx keep it and surface the refresh's own error (the refresh rate limit is per IP and shared behind a
  proxy, so treating those as "signed out" would log users out at random). Logout clears the store synchronously and
  revokes server-side best effort (5 s timeout); a session generation counter in `AuthStore` makes a token that
  arrives after logout be dropped instead of signing the client back in. A lint guard bans tokens or passwords in web storage, `innerHTML`,
  `bypassSecurityTrust*` and `eval(`. Cost: a tab reload costs one refresh call, and XSS could still use the in-memory
  token during its lifetime (mitigated by Angular's template escaping, the guard and the planned CSP).
- **Runtime i18n with Transloco, not compile-time `@angular/localize`.** Compile-time i18n builds one bundle per locale
  and needs a URL or deployment per language; the product wants users to switch language in the running app (including
  the login page) and to switch `dir` at runtime. Transloco loads a JSON file per language lazily, supports params,
  and is easy to test and to check for key parity (`i18n:check`, unit tests). Cost: strings are looked up at runtime (a
  missing key shows the key; parity checks mitigate) and no ICU extraction tooling.
- **Same-origin dev proxy, no CORS.** `proxy.conf.json` forwards `/api` and `/health`, so the `SameSite=Strict` cookie
  works and no CORS policy exists. Production plan (Phase 11): a reverse proxy serves the static client and `/api` on
  one origin and sets the security headers including the CSP (see `docs/FRONTEND.md`). CORS with credentials stays a
  deliberate, reviewed change if a separate origin is ever needed.
- **`returnUrl` sanitisation.** After login or password change the app navigates only to an in-app path: it must start
  with a single `/`, may not start with `//` or `/\`, and is applied with `navigateByUrl`. This prevents open
  redirects through `?returnUrl=`.
- **`ApiError` mapping by problem `type`.** The server's stable `type` URIs (`PROBLEM_TYPES`; a `test:guard` script
  compares them with `src/EnterpriseRag.API/Http/ProblemTypes.cs` read from the repository and skips if that file is
  absent; the unit test only compares against a hand-copied list) select a translation key (`messageKeyFor`). The server `detail` and status text are never displayed; the
  correlation id is shown for 5xx only. Unknown types fall back to a generic message.
- **Temporary password shown once.** Admin create/reset returns a temporary password a single time. The dialog is not
  dismissable (no Escape, no backdrop click, `closeOnNavigation: false` so the Back button cannot discard it unseen),
  offers copy, and the value is not stored or logged.
- **Forced password change mirrored in the client**, enforced by the server: `mustChangeGuard` covers every signed-in
  child route and the interceptor reacts to 403 `password-change-required`. The client password policy uses the same
  ASCII character classes as the server.

## Consequences
- Language, RTL and theme logic live in the client; the server only returns codes and types.
- Every new user-visible string must be added to three files; CI fails otherwise.
- The initial bundle is about 547 kB raw / 132 kB transfer, the baseline for Angular + Material + Transloco with every
  feature lazy; the initial warning budget is 600 kB (error 1 MB) and is revisited when exceeded.
- (Phase 2b state, resolved in Phase 3 Task 1: the built `index.html` had an inline script (critical-CSS loader) and fonts
  came from Google; see "Implemented" below.)

## Implemented: self-hosted fonts, no inline loader script (Phase 3 Task 1, 2026-12-16)
Decision (recorded in Phase 2b): the app depended on Google Fonts at runtime and build time and the production
`index.html` carried an inline critical-CSS loader script; GDPR (visitor IP to Google), a strict CSP
(`script-src 'self'`, `font-src 'self'`), offline use and Arabic glyph coverage required self-hosting.

Implemented as decided, with these specifics:
- Fonts from npm, woff2 only: `@fontsource/roboto` (300/400/500, latin + latin-ext), `@fontsource/noto-sans-arabic`
  (400/500/700, arabic) and `@fontsource/material-symbols-outlined` (400, latin). All SIL OFL 1.1; the licence texts ship in
  `public/third-party-font-licenses.txt`. The `material-symbols` package (Apache 2.0) was rejected: its Outlined font is
  4.0 MB (variable) against 325 kB for the fontsource static file with the same ligatures.
- Google `<link>`s removed from `index.html`; production `optimization` is `{ scripts: true, styles: { minify: true,
  inlineCritical: false }, fonts: false }`; `MatIconRegistry.setDefaultFontSetClass('material-symbols-outlined',
  'mat-ligature-font')` in an app initializer.
- Also in this task: an app initializer preloads the active translation file before the first render (fixes the
  start-up "Missing translation for 'kb.paginator.*'" warnings).
- Enforcement: `npm run check:build-csp` (CI `frontend` job) fails on any inline `<script>` or external origin in the
  build, and `e2e/csp.spec.ts` runs the real flows against the **production build** under the strict policy with zero
  `securitypolicyviolation` events (the dev server cannot satisfy a strict CSP: Vite HMR; see docs/FRONTEND.md).

Consequences: initial bundle 549.16 -> 555.54 kB raw (133.71 kB transfer; +6 kB of `@font-face` CSS, still below the
600 kB warning); about 595 kB of font files are served separately (icon font 325.5 kB, Roboto 6 files of 15-22 kB, Noto
Sans Arabic 3 files of 49-53 kB; the browser fetches only what the shown characters need). The build no longer needs
internet access. `npm run e2e` now builds the app and serves it (second Playwright webServer, about 10 s extra). The
icon font is the full ligature set, not a subset; subsetting to the used icons would need a font toolchain and is left
as an optimisation. The CSP header itself is still to be set by the web server (Phase 11).
- Authorization stays on the server; client guards (`adminGuard`, `mustChangeGuard`) are usability only.
- No native-speaker review of Arabic and German has been done.

## E2E strategy (Phase 2b hardening)
- **Full-stack Playwright, not a mocked UI.** `@playwright/test` (Chromium desktop + a Pixel 7 project for `@mobile`
  specs) drives the real chain: SQL Server -> migrated database -> API in Release -> Angular dev server with the
  same-origin proxy. Network interception (`page.route`) is used only to simulate an unreachable API/gateway (D8).
  Accessibility is checked with `@axe-core/playwright` (serious/critical violations fail). Reason: the defects found by
  the real-browser verification (layout, focus, bidi, cross-tab logout, proxy errors) live between the client, the
  cookie/refresh protocol and the server, where unit tests with mocks cannot see them.
- **Test data only through the public API.** Global setup signs in the seeded admin and performs the forced password
  change through the API; fixtures create users (temporary password changed via the API) and knowledge bases with
  per-run/per-worker unique names. Nothing writes to the database directly, so the suite also exercises the API
  contract and needs no knowledge of the schema.
- **Per-worker admin session chain.** The refresh cookie rotates on every use and reuse revokes the session family, so
  a saved `storageState` can only be continued by one chain of contexts: the first worker takes over the global-setup
  state, other workers sign in once, and the rotated state is carried from test to test. Tests that sign out or change
  passwords use their own users.
- **Raised auth rate limits only in E2E.** All clients of the suite share one IP, so the per-IP limits (login 10/min,
  refresh 30/min) were made configurable (`RateLimit:*`, validated; defaults unchanged) and `e2e-stack` sets 1000/3000
  for the API it starts. Production and the API integration tests keep the defaults.
- **Fresh database per CI run.** The CI job uses an ephemeral SQL Server service container (see
  `docs/INFRASTRUCTURE.md`), so runs are independent; locally a dedicated `EnterpriseRagE2e` database keeps the
  developer's data untouched, and specs never rely on an empty database.
- Consequences: the suite needs Docker (local) and takes about a minute locally (2 workers); retries are capped at 1 in
  CI and flakes are fixed rather than hidden (`failOnFlakyTests` in CI: a pass on retry fails the run); no test is
  skipped or `fixme`.
