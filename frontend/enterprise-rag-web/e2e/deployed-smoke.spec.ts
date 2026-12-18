/**
 * Smoke test of the DEPLOYED stack (Compose profile `deploy`: nginx `web` -> `api` -> `db`), through the one published
 * origin (default http://localhost:8080). Runs only in the `deployed` project (playwright.deployed.config.ts):
 * `node scripts/deploy-local.mjs smoke`, or `npm run e2e:deployed` with E2E_BASE_URL / E2E_ADMIN_EMAIL /
 * E2E_ADMIN_PASSWORD (the seeded admin from .env). Never part of `npm run e2e`.
 *
 * It CHANGES THE SEEDED ADMIN'S PASSWORD, once per stack lifetime: the first run signs in with SEED_ADMIN_PASSWORD, is
 * forced to /change-password and sets a generated password, which is kept ONLY in this process and in the git-ignored
 * `e2e/.auth/deployed-admin.json` (never in .env, never printed). Later runs sign in with that saved password; after
 * `deploy-local.mjs reset --yes` the saved password is rejected once and the seed flow runs again. E2E_ADMIN_NEW_PASSWORD
 * overrides the saved value (e.g. when the file was deleted). Each run leaves one knowledge base behind.
 *
 * LOGIN BUDGET: the stack runs with PRODUCTION rate limits (login + password change: 10 per minute per client IP) and
 * the account lockout (5 failures). Per run: first run 3 (seed sign-in, password change, second-context sign-in);
 * later runs 2 (saved-password sign-in, second-context sign-in); after a reset 4 (+1 rejected saved password). No
 * retries (the config sets 0). Three back-to-back runs stay below 10/min.
 */
import { Page, Response, expect, test } from '@playwright/test';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { submitAuthForm, t } from './support/ui';

const baseUrl = (process.env['E2E_BASE_URL'] || 'http://localhost:8080').replace(/\/$/, '');
const adminEmail = process.env['E2E_ADMIN_EMAIL'] || 'admin@local.test';
const SAVED_FILE = path.resolve(__dirname, '.auth', 'deployed-admin.json');

/** The policy served by nginx (frontend/enterprise-rag-web/nginx/security-headers.conf, docs/FRONTEND.md). */
const EXPECTED_CSP: Record<string, string> = {
  'default-src': "'self'",
  'script-src': "'self'",
  'style-src': "'self' 'unsafe-inline'",
  'img-src': "'self' data:",
  'font-src': "'self'",
  'connect-src': "'self'",
  'object-src': "'none'",
  'base-uri': "'self'",
  'frame-ancestors': "'none'",
  'form-action': "'self'",
};

const parseCsp = (header: string): Record<string, string> =>
  Object.fromEntries(
    header
      .split(';')
      .map((d) => d.trim())
      .filter(Boolean)
      .map((d) => {
        const [name, ...values] = d.split(/\s+/);
        return [name.toLowerCase(), values.join(' ')];
      }),
  );

interface Violation {
  directive: string;
  blocked: string;
}

/** Records `securitypolicyviolation` events of every document the page loads (read with `violations`). */
async function trackCspViolations(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const w = window as unknown as { __cspViolations: unknown[] };
    w.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) =>
      w.__cspViolations.push({ directive: e.effectiveDirective, blocked: e.blockedURI }),
    );
  });
}

const violations = (page: Page): Promise<Violation[]> =>
  page.evaluate(() => (window as unknown as { __cspViolations: Violation[] }).__cspViolations);

/** Strong password for the app policy (upper, lower, digit; 28 chars). */
const strongPassword = () => `Aa1-${randomBytes(18).toString('base64url')}`;

function savedPassword(): string | undefined {
  if (process.env['E2E_ADMIN_NEW_PASSWORD']) return process.env['E2E_ADMIN_NEW_PASSWORD'];
  if (!existsSync(SAVED_FILE)) return undefined;
  try {
    const saved = JSON.parse(readFileSync(SAVED_FILE, 'utf8')) as Record<string, string>;
    return saved['baseUrl'] === baseUrl && saved['email'] === adminEmail
      ? saved['password']
      : undefined;
  } catch {
    return undefined;
  }
}

function savePassword(password: string): void {
  mkdirSync(path.dirname(SAVED_FILE), { recursive: true });
  writeFileSync(
    SAVED_FILE,
    `${JSON.stringify({ baseUrl, email: adminEmail, password }, null, 2)}\n`,
    {
      mode: 0o600,
    },
  );
}

function signIn(page: Page, password: string): Promise<Response> {
  return submitAuthForm(page, {
    path: '/api/auth/login',
    fill: async () => {
      await page.getByLabel(t('en', 'login.email'), { exact: true }).fill(adminEmail);
      await page.getByLabel(t('en', 'login.password'), { exact: true }).fill(password);
    },
    submit: page.getByRole('button', { name: t('en', 'login.submit') }),
  });
}

const kbListHeading = (page: Page) =>
  page.getByRole('heading', { level: 1, name: t('en', 'kb.title') });

const kbListLink = (page: Page, name: string) =>
  page
    .getByRole('table', { name: t('en', 'kb.list.tableLabel') })
    .getByRole('link', { name, exact: true });

test.describe('deployed stack: anonymous', () => {
  test('Root_Anonymous_RedirectsToLogin_WithSecurityHeaders_AndNoCspViolations', async ({
    page,
  }) => {
    await trackCspViolations(page);

    const response = await page.goto('/');

    expect(response?.status()).toBe(200);
    const headers = response!.headers();
    expect(parseCsp(headers['content-security-policy'] ?? '')).toEqual(EXPECTED_CSP);
    expect(headers['x-content-type-options']).toBe('nosniff');
    expect(headers['referrer-policy']).toBe('no-referrer');
    expect(headers['x-frame-options']).toBe('DENY');
    await expect(page).toHaveURL(/\/login(\?|$)/);
    await expect(page.getByRole('heading', { name: t('en', 'login.heading') })).toBeVisible();
    await page.waitForLoadState('networkidle');
    expect(await violations(page)).toEqual([]);
  });

  test('Proxy_ExposesOnlyTheIntendedEndpoints', async ({ request }) => {
    for (const [url, status] of [
      ['/swagger', 404],
      ['/swagger/index.html', 404],
      ['/health', 404],
      ['/health/foo', 404],
      ['/health/live', 200],
      ['/health/ready', 200],
      ['/api/me', 401],
    ] as const) {
      const res = await request.get(url, { maxRedirects: 0 });
      expect(res.status(), `GET ${url}`).toBe(status);
    }
  });
});

test.describe('deployed stack: seeded admin', () => {
  test.describe.configure({ mode: 'serial' });

  let page: Page;
  let adminPassword: string;
  const kbName = `0 Deployed smoke ${String(9e12 - Date.now()).padStart(13, '0')}`; // newest sorts first

  test.beforeAll(async ({ browser }) => {
    page = await (await browser.newContext({ baseURL: baseUrl, locale: 'en-US' })).newPage();
    await trackCspViolations(page);
  });

  test.afterAll(async () => {
    await page?.context().close();
  });

  test('SeededAdmin_SignsIn_ChangesThePasswordOncePerStack_AndLandsHome', async () => {
    await page.goto('/login');
    await expect(page.getByRole('heading', { name: t('en', 'login.heading') })).toBeVisible();

    const saved = savedPassword();
    if (saved) {
      const res = await signIn(page, saved);
      if (res.status() === 200) {
        // An earlier run against this stack already did the forced change.
        test
          .info()
          .annotations.push({
            type: 'note',
            description: 'seed password already changed; saved password used',
          });
        adminPassword = saved;
        await expect(page).toHaveURL(/\/knowledge-bases$/);
        await expect(kbListHeading(page)).toBeVisible();
        expect(await violations(page)).toEqual([]);
        return;
      }
      expect(res.status(), 'the saved password is merely stale (stack was reset)').toBe(401);
    }

    const seed = process.env['E2E_ADMIN_PASSWORD'];
    expect(seed, 'E2E_ADMIN_PASSWORD (SEED_ADMIN_PASSWORD from .env) is required').toBeTruthy();
    const res = await signIn(page, seed!);
    expect(
      res.status(),
      `sign-in with the seed password (401 here: the password was changed and ${SAVED_FILE} is missing or stale; ` +
        'set E2E_ADMIN_NEW_PASSWORD or reset the stack)',
    ).toBe(200);
    await expect(page).toHaveURL(/\/change-password/);
    await expect(page.getByText(t('en', 'changePassword.banner'))).toBeVisible();

    const next = strongPassword();
    savePassword(next); // before submitting: a crash after the change must not lose the new password
    const change = await submitAuthForm(page, {
      path: '/api/auth/password',
      fill: async () => {
        await page.getByLabel(t('en', 'changePassword.current'), { exact: true }).fill(seed!);
        await page.getByLabel(t('en', 'changePassword.new'), { exact: true }).fill(next);
        await page.getByLabel(t('en', 'changePassword.confirm'), { exact: true }).fill(next);
      },
      submit: page.getByRole('button', { name: t('en', 'changePassword.submit') }),
    });
    expect(change.status()).toBe(204);
    adminPassword = next;

    await expect(page).toHaveURL(/\/knowledge-bases$/);
    await expect(kbListHeading(page)).toBeVisible();
    expect(await violations(page)).toEqual([]);
  });

  test('Admin_CreatesKnowledgeBase_SeesItInTheList_AndSignsOut', async () => {
    await page.getByRole('button', { name: t('en', 'kb.list.new') }).click();
    const dialog = page.getByRole('dialog', { name: t('en', 'kb.create.title') });
    await dialog.getByRole('textbox', { name: t('en', 'kb.create.name') }).fill(kbName);
    const created = page.waitForResponse(
      (r) =>
        r.request().method() === 'POST' && new URL(r.url()).pathname === '/api/knowledge-bases',
    );
    await dialog.getByRole('button', { name: t('en', 'kb.create.submit') }).click();
    expect((await created).status()).toBe(201);
    await expect(page).toHaveURL(/\/knowledge-bases\/[0-9a-f-]{36}$/);
    await expect(page.getByRole('heading', { level: 1, name: kbName, exact: true })).toBeVisible();

    await page
      .getByRole('link', { name: t('en', 'nav.knowledgeBases') })
      .first()
      .click();
    await expect(kbListLink(page, kbName)).toBeVisible();

    await page.getByRole('button', { name: t('en', 'user.menu') }).click();
    const logout = page.waitForResponse((r) => new URL(r.url()).pathname === '/api/auth/logout');
    await page.getByRole('menuitem', { name: t('en', 'user.logout') }).click();
    expect((await logout).status()).toBe(204);
    await expect(page).toHaveURL(/\/login(\?|$)/);
    expect(await violations(page)).toEqual([]);
  });

  test('SecondBrowserContext_SignsInWithTheNewPassword_AndSeesTheKnowledgeBase', async ({
    browser,
  }) => {
    const context = await browser.newContext({ baseURL: baseUrl, locale: 'en-US' });
    try {
      const second = await context.newPage();
      await trackCspViolations(second);
      await second.goto('/login');

      const res = await signIn(second, adminPassword);
      expect(res.status()).toBe(200);
      await expect(second).toHaveURL(/\/knowledge-bases$/);
      await kbListLink(second, kbName).click();
      await expect(
        second.getByRole('heading', { level: 1, name: kbName, exact: true }),
      ).toBeVisible();
      await expect(second.getByRole('button', { name: t('en', 'user.menu') })).toBeVisible();
      expect(await violations(second)).toEqual([]);
    } finally {
      await context.close();
    }
  });
});
