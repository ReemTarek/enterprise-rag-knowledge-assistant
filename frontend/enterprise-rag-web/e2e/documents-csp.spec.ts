/**
 * The Documents tab against the PRODUCTION build under the strict Content-Security-Policy (project `chromium-prod`,
 * tag `@prod`; same setup as csp.spec.ts): upload with a visible progress bar (Material sets its bar styles through the
 * CSSOM), the blob download, the version history, rename and delete dialogs, and Arabic. Expects no CSP violation, no
 * console error and no request to another origin. Uses the admin chain (no UI sign-in).
 */
import { Request } from '@playwright/test';
import { collectConsoleErrors } from './support/console';
import { enforceStrictCsp, violations } from './support/csp';
import {
  downloadFrom,
  dropzoneInput,
  expectUploaded,
  openDocuments,
  queueItem,
  rowFor,
  rows,
} from './support/documents';
import { MB, pdfFile, textOfSize, txtFile } from './support/files';
import { expect, test } from './support/fixtures';
import { leaveEnglishForNextTest, switchLanguage, t } from './support/ui';
import { uniqueSuffix } from './support/unique';

test.describe('documents under the strict CSP (production build)', () => {
  test('DocumentsTab_FullFlow_HasNoCspViolationsAndNoExternalRequests @prod', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'CSP docs KB');
    const pdf = pdfFile(`csp-${uniqueSuffix()}.pdf`);
    const slow = textOfSize(`slow-${uniqueSuffix()}.txt`, 3 * MB);
    const extra = txtFile(`extra-${uniqueSuffix()}.txt`);
    const errors = collectConsoleErrors(page);
    const requests: Request[] = [];
    page.on('request', (r) => requests.push(r));
    const csp = await enforceStrictCsp(page);
    await openDocuments(page, kb);

    // A throttled upload keeps the determinate progress bar on screen long enough to be measured.
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('Network.enable');
    await cdp.send('Network.emulateNetworkConditions', {
      offline: false,
      latency: 0,
      downloadThroughput: -1,
      uploadThroughput: 1 * MB,
    });
    await dropzoneInput(page).setInputFiles(slow);
    const bar = queueItem(page, slow.name).getByRole('progressbar');
    await expect(bar).toHaveAttribute('aria-valuenow', /^([1-9]|[1-9]\d)$/);
    await expect(queueItem(page, slow.name)).toHaveAttribute('data-status', 'done');
    await cdp.send('Network.emulateNetworkConditions', {
      offline: false,
      latency: 0,
      downloadThroughput: -1,
      uploadThroughput: -1,
    });

    await dropzoneInput(page).setInputFiles([pdf, extra]);
    await expectUploaded(page, pdf, extra);
    const row = rowFor(page, pdf.name.replace(/\.pdf$/, ''));
    const saved = await downloadFrom(page, row.getByTestId('download'));
    expect(saved.bytes.equals(pdf.buffer)).toBe(true);

    await row.getByTestId('versions').click();
    await expect(page.getByRole('dialog').getByTestId('version-row')).toHaveCount(1);
    await page.keyboard.press('Escape');
    await row.getByTestId('rename').click();
    await page
      .getByRole('dialog')
      .getByLabel(t('en', 'documents.rename.label'))
      .fill(`Renamed ${uniqueSuffix()}`);
    await page.getByTestId('rename-save').click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await rows(page).first().getByTestId('delete').click();
    await expect(page.getByRole('dialog')).toBeVisible();
    await page.getByTestId('confirm-no').click();

    await switchLanguage(page, 'en', 'ar');
    await expect(page.getByTestId('choose-files')).toHaveText(t('ar', 'documents.dropzone.choose'));
    await expect(rows(page)).toHaveCount(3);

    const hosts = new Set(
      requests
        .filter((r) => !/^(data|blob|about):/.test(r.url()))
        .map((r) => new URL(r.url()).hostname),
    );
    expect([...hosts].filter((h) => h !== 'localhost' && h !== '127.0.0.1')).toEqual([]);
    expect(csp.served(), 'the CSP header was applied to the document').toBeGreaterThan(0);
    expect(await violations(page)).toEqual([]);
    expect(errors.unexpected()).toEqual([]);
    await leaveEnglishForNextTest(page);
    await expect(page.getByRole('button', { name: t('ar', 'user.menu') })).toBeVisible();
  });
});
