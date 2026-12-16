/**
 * Self-hosted fonts and a strict Content-Security-Policy, against the PRODUCTION build (project `chromium-prod`, tag
 * `@prod`: `npm run build` + scripts/serve-dist.mjs, same-origin `/api` proxy). The Angular dev server cannot satisfy
 * `script-src 'self'` (Vite/HMR injects inline scripts and styles), so the CSP can only be asserted on the build.
 * The CSP is applied by this spec (`page.route` on the document response), so it checks the build output, not the
 * static server. Flow: UI sign-in (en) -> knowledge bases -> knowledge base detail -> admin users -> Arabic.
 * One UI sign-in per test (3 per run); the admin sessions created here are never signed out.
 */
import { Page, Request, TestInfo } from '@playwright/test';
import { expect, test } from './support/fixtures';
import { collectConsoleErrors } from './support/console';
import { env } from './support/env';
import { submitAuthForm, switchLanguage, t } from './support/ui';

/** The policy recommended in docs/FRONTEND.md (kept identical on purpose). */
const STRICT_CSP =
  "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data:; " +
  "connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

interface Violation {
  directive: string;
  blocked: string;
  source: string;
}

/** Serves every document response with the strict CSP header and records violations in the page. */
async function enforceStrictCsp(page: Page): Promise<{ served: () => number }> {
  let served = 0;
  await page.route('**/*', async (route) => {
    if (route.request().resourceType() !== 'document') return route.fallback();
    const response = await route.fetch();
    served++;
    await route.fulfill({
      response,
      headers: { ...response.headers(), 'content-security-policy': STRICT_CSP },
    });
  });
  await page.addInitScript(() => {
    const w = window as unknown as { __cspViolations: unknown[] };
    w.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) =>
      w.__cspViolations.push({
        directive: e.effectiveDirective,
        blocked: e.blockedURI,
        source: `${e.sourceFile}:${e.lineNumber}`,
      }),
    );
  });
  return { served: () => served };
}

const violations = (page: Page): Promise<Violation[]> =>
  page.evaluate(() => (window as unknown as { __cspViolations: Violation[] }).__cspViolations);

async function signInAsAdmin(page: Page): Promise<void> {
  await page.goto('/login');
  await submitAuthForm(page, {
    path: '/api/auth/login',
    fill: async () => {
      await page.getByLabel(t('en', 'login.email'), { exact: true }).fill(env.adminEmail);
      await page.getByLabel(t('en', 'login.password'), { exact: true }).fill(env.adminNewPassword);
    },
    submit: page.getByRole('button', { name: t('en', 'login.submit') }),
  });
  await expect(page.getByRole('heading', { level: 1, name: t('en', 'kb.title') })).toBeVisible();
}

/** KB list -> KB detail -> admin users (English, through the real navigation). */
async function walkEnglishScreens(page: Page): Promise<void> {
  // The list is paginated and shared with other specs: open whichever knowledge base comes first (one exists: the
  // test created it through the API).
  const first = page.getByRole('table').getByRole('link').first();
  await expect(first).toBeVisible();
  const name = ((await first.textContent()) ?? '').trim();
  await first.click();
  await expect(page.getByRole('heading', { level: 1, name, exact: true })).toBeVisible();
  await page
    .getByRole('link', { name: t('en', 'nav.administration') })
    .first()
    .click();
  await expect(page).toHaveURL(/\/admin/);
  await expect(
    page.getByRole('heading', { level: 1, name: t('en', 'admin.users.title') }),
  ).toBeVisible();
}

test.describe('self-hosted fonts and strict CSP (production build)', () => {
  test('Build_HasNoExternalFontRequests @prod', async ({ page, adminApi, kbFactory }) => {
    await kbFactory.create(adminApi, 'CSP KB');
    const requests: Request[] = [];
    page.on('request', (r) => requests.push(r));

    await signInAsAdmin(page);
    await walkEnglishScreens(page);
    await switchLanguage(page, 'en', 'ar');
    await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await page.waitForLoadState('networkidle');

    const hosts = new Set(
      requests
        .filter((r) => !/^(data|blob|about):/.test(r.url()))
        .map((r) => new URL(r.url()).hostname),
    );
    expect([...hosts].filter((h) => h !== 'localhost' && h !== '127.0.0.1')).toEqual([]);
    expect(requests.filter((r) => /fonts\.(googleapis|gstatic)\.com/.test(r.url()))).toEqual([]);
    // The fonts really came from this origin.
    const fontFiles = requests.filter((r) => r.resourceType() === 'font').map((r) => r.url());
    expect(fontFiles.length).toBeGreaterThan(0);
    expect(
      fontFiles.every((u) => new URL(u).hostname === 'localhost' && u.endsWith('.woff2')),
    ).toBe(true);
    expect(fontFiles.some((u) => u.includes('material-symbols-outlined'))).toBe(true);
    expect(fontFiles.some((u) => u.includes('noto-sans-arabic'))).toBe(true);
    // Ends on an authenticated assertion.
    await expect(page.getByRole('button', { name: t('ar', 'user.menu') })).toBeVisible();
  });

  test('Page_IsServedWithStrictCsp_WithoutViolations @prod', async ({
    page,
    adminApi,
    kbFactory,
  }) => {
    await kbFactory.create(adminApi, 'CSP KB');
    const errors = collectConsoleErrors(page);
    const csp = await enforceStrictCsp(page);

    await signInAsAdmin(page);
    await walkEnglishScreens(page);
    await switchLanguage(page, 'en', 'ar');
    await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await page
      .getByRole('link', { name: t('ar', 'nav.knowledgeBases') })
      .first()
      .click();
    await expect(page.getByRole('heading', { level: 1, name: t('ar', 'kb.title') })).toBeVisible();

    expect(csp.served(), 'the CSP header was applied to the document').toBeGreaterThan(0);
    expect(await violations(page)).toEqual([]);
    // Chromium also logs every violation as a console error ("Refused to ...").
    expect(errors.unexpected()).toEqual([]);
  });

  test('Csp_IsEnforced_InlineScriptIsBlocked @prod', async ({ page }) => {
    // Guards the test above: proves the header really is in force (otherwise "no violations" would mean nothing).
    await enforceStrictCsp(page);
    await page.goto('/login');
    await expect(page.getByRole('heading', { name: t('en', 'login.heading') })).toBeVisible();

    const ran = await page.evaluate(() => {
      const s = document.createElement('script');
      s.textContent = 'window.__inlineRan = true';
      document.head.append(s);
      return (window as unknown as { __inlineRan?: boolean }).__inlineRan === true;
    });

    expect(ran).toBe(false);
    await expect
      .poll(() => violations(page))
      .toEqual([expect.objectContaining({ directive: 'script-src-elem' })]);
  });

  test('Icons_RenderAsGlyphs @prod', async ({ page }) => {
    await signInAsAdmin(page);

    const icon = page.locator('mat-icon').filter({ visible: true }).first();
    await expect(icon).toBeVisible();
    const info = await icon.evaluate(async (el) => {
      await document.fonts.load('24px "Material Symbols Outlined"', el.textContent ?? '');
      const range = document.createRange();
      range.selectNodeContents(el);
      return {
        fontFamily: getComputedStyle(el).fontFamily,
        text: el.textContent?.trim() ?? '',
        fontLoaded: document.fonts.check('24px "Material Symbols Outlined"'),
        textWidth: range.getBoundingClientRect().width,
      };
    });

    expect(info.fontFamily).toContain('Material Symbols Outlined');
    // The text is a ligature NAME (e.g. "menu"); it renders as one glyph (about 24 px), not as letters (about 50 px).
    expect(info.text.length).toBeGreaterThan(2);
    expect(info.fontLoaded).toBe(true);
    expect(info.textWidth).toBeLessThanOrEqual(26);
    await expect(page.getByRole('button', { name: t('en', 'user.menu') })).toBeVisible();
  });

  test('Arabic_UsesSelfHostedNotoSansArabic @prod', async ({ page }, testInfo: TestInfo) => {
    await signInAsAdmin(page);
    await switchLanguage(page, 'en', 'ar');
    await expect(page.getByRole('heading', { level: 1, name: t('ar', 'kb.title') })).toBeVisible();

    const loaded = await page.evaluate(async () => {
      await document.fonts.load('16px "Noto Sans Arabic"', 'مرحبا');
      return {
        check: document.fonts.check('16px "Noto Sans Arabic"', 'مرحبا'),
        faces: [...document.fonts]
          .filter((f) => f.family.includes('Noto Sans Arabic') && f.status === 'loaded')
          .map((f) => f.weight),
        stack: getComputedStyle(document.body).fontFamily,
      };
    });

    expect(loaded.check).toBe(true);
    expect(loaded.faces.length).toBeGreaterThan(0);
    expect(loaded.stack).toContain('Roboto');
    expect(loaded.stack).toContain('Noto Sans Arabic');
    const screenshot = testInfo.outputPath('arabic-kb-list.png');
    await page.screenshot({ path: screenshot, fullPage: true });
    await testInfo.attach('arabic-kb-list', { path: screenshot, contentType: 'image/png' });
    await expect(page.getByRole('button', { name: t('ar', 'user.menu') })).toBeVisible();
  });
});
