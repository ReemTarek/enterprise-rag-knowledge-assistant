import { defineConfig, devices } from '@playwright/test';

/**
 * Deployed-stack smoke test (project `deployed`): Chromium -> the Compose `deploy` stack (nginx web container ->
 * API -> SQL Server) exactly as a user gets it from `node scripts/deploy-local.mjs up`. No webServer and no global
 * setup: the stack must already run. Normally started through `node scripts/deploy-local.mjs smoke` (passes the URL
 * and the seeded admin from .env); directly: `npm run e2e:deployed` with E2E_BASE_URL / E2E_ADMIN_EMAIL /
 * E2E_ADMIN_PASSWORD set. Kept out of `npm run e2e` (playwright.config.ts ignores the spec). docs/FRONTEND.md.
 */
const ci = !!process.env['CI'];

export default defineConfig({
  testDir: 'e2e',
  testMatch: 'deployed-smoke.spec.ts',
  fullyParallel: false,
  workers: 1,
  forbidOnly: ci,
  // No retries: a retry would spend extra sign-ins against the production rate limit (10/min per client IP).
  retries: 0,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  reporter: [['list'], ['html', { open: 'never', outputFolder: 'playwright-report-deployed' }]],
  outputDir: 'test-results-deployed',
  use: {
    baseURL: (process.env['E2E_BASE_URL'] || 'http://localhost:8080').replace(/\/$/, ''),
    locale: 'en-US',
    // Off on purpose: traces record fill() values, i.e. the admin passwords of the deployed stack. Never upload this
    // project's report/results as CI artifacts.
    trace: 'off',
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'deployed', use: { ...devices['Desktop Chrome'] } }],
});
