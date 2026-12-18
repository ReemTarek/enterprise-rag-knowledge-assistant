import { defineConfig, devices } from '@playwright/test';

/**
 * Full-stack E2E: Chromium -> Angular dev server (started here, `npm start`, proxy to the API) -> real API -> SQL.
 * The API and SQL Server are NOT started by Playwright: run `npm run e2e:stack` locally (CI starts them in its own
 * steps). Global setup fails fast with instructions when the API is not ready. See docs/FRONTEND.md "E2E tests".
 *
 * Tags: tests tagged `@mobile` run only in `chromium-mobile` (responsive/shell specs); tests tagged `@prod` run only
 * in `chromium-prod` against the PRODUCTION build (`npm run build`, then scripts/serve-dist.mjs: static files + the same
 * `/api` proxy; strict-CSP spec); everything else runs only in `chromium` (desktop, dev server).
 */
const baseURL = process.env['E2E_BASE_URL'] || 'http://localhost:4200';
const ci = !!process.env['CI'];
// The production build (served by scripts/serve-dist.mjs) for the strict-CSP spec; tests tagged @prod run only there.
const prodBaseURL = `http://localhost:${process.env['E2E_PROD_PORT'] || 4300}`;

export default defineConfig({
  testDir: 'e2e',
  // The deployed-stack smoke test has its own config/project (playwright.deployed.config.ts, `npm run e2e:deployed`).
  testIgnore: 'deployed-smoke.spec.ts',
  globalSetup: './e2e/global-setup.ts',
  fullyParallel: false,
  forbidOnly: ci,
  retries: ci ? 1 : 0,
  // A test that only passes on retry fails the CI run (flakiness is reported, not hidden by the retry).
  failOnFlakyTests: ci,
  // 2 workers by default for resource/stability reasons (one Angular dev server, one API and SQL Server share the
  // machine/runner). The E2E stack (scripts/e2e-stack.mjs) raises the API's per-IP auth rate limits, so the
  // production 10/30-per-minute limits are not the constraint. E2E_WORKERS overrides (e.g. 1 while debugging).
  workers: Number(process.env['E2E_WORKERS'] || 2),
  // Generous because test-data setup waits out a 429 window (Retry-After) instead of failing.
  timeout: 90_000,
  expect: { timeout: 10_000 },
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL,
    locale: 'en-US',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'] },
      grepInvert: /@mobile|@prod/,
    },
    {
      name: 'chromium-mobile',
      use: { ...devices['Pixel 7'] },
      grep: /@mobile/,
    },
    {
      name: 'chromium-prod',
      use: { ...devices['Desktop Chrome'], baseURL: prodBaseURL },
      grep: /@prod/,
    },
  ],
  webServer: [
    {
      command: 'npm start',
      url: baseURL,
      reuseExistingServer: !ci,
      timeout: 180_000,
      stdout: 'ignore',
      stderr: 'pipe',
    },
    {
      // Build first (fresh output, also locally), then serve it. The build takes about 10 s.
      command: 'npm run build && node scripts/serve-dist.mjs',
      url: prodBaseURL,
      reuseExistingServer: !ci,
      timeout: 180_000,
      stdout: 'ignore',
      stderr: 'pipe',
    },
  ],
});
