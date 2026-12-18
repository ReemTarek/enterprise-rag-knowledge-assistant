import { JSHandle, Locator, Page, expect } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import { KnowledgeBase } from './api';
import { TestFile } from './files';
import { Lang, gotoSignedIn, t } from './ui';

/** Shared page helpers for the document specs (locators use the app's data-testid hooks, see docs/FRONTEND.md). */

/** Opens a knowledge base on its Documents tab and waits for the list (rows or the empty state). */
export async function openDocuments(
  page: Page,
  kb: Pick<KnowledgeBase, 'id' | 'name'>,
  lang: Lang = 'en',
): Promise<void> {
  await gotoSignedIn(page, `/knowledge-bases/${kb.id}`);
  await expect(page.getByRole('heading', { level: 1, name: kb.name, exact: true })).toBeVisible();
  await page.getByRole('tab', { name: t(lang, 'kb.detail.tabs.documents') }).click();
  await expect(
    page.getByRole('heading', { level: 2, name: t(lang, 'documents.heading') }),
  ).toBeVisible();
  await expectListSettled(page);
}

export const rows = (page: Page): Locator => page.getByTestId('document-row');

/** The list finished loading: at least one row, or the empty state, or the failed-uploads notice. */
export async function expectListSettled(page: Page): Promise<void> {
  await expect(
    page.getByTestId('empty-state').or(rows(page).first()).or(page.getByTestId('documents-error')),
  ).toBeVisible();
}

/** The row whose title contains `text` (titles carry a unique suffix). */
export const rowFor = (page: Page, text: string): Locator => rows(page).filter({ hasText: text });

export const queueItem = (page: Page, name: string): Locator =>
  page.getByTestId('queue-item').filter({ hasText: name });

/** The (hidden) native file input of the dropzone: the real picker UI opens it. */
export const dropzoneInput = (page: Page): Locator =>
  page.getByTestId('dropzone').locator('input[type=file]');

/** Chooses files through the picker input and waits for each to settle (done or error). */
export async function uploadViaUi(page: Page, ...files: TestFile[]): Promise<void> {
  await dropzoneInput(page).setInputFiles(files);
  for (const file of files)
    await expect(queueItem(page, file.name)).toHaveAttribute(
      'data-status',
      /^(done|error|cancelled)$/,
    );
}

export async function expectUploaded(page: Page, ...files: TestFile[]): Promise<void> {
  for (const file of files) {
    await expect(queueItem(page, file.name)).toHaveAttribute('data-status', 'done');
  }
}

/** Clicks `trigger` and returns the downloaded file's name and bytes. */
export async function downloadFrom(
  page: Page,
  trigger: Locator,
): Promise<{ name: string; bytes: Buffer }> {
  const [download] = await Promise.all([page.waitForEvent('download'), trigger.click()]);
  const path = await download.path();
  return { name: download.suggestedFilename(), bytes: await readFile(path) };
}

/** A DataTransfer holding `file`, built in the page (a real File, so the app sees what a drop delivers). */
export function dataTransferWith(page: Page, file: TestFile): Promise<JSHandle<DataTransfer>> {
  return page.evaluateHandle(
    ({ name, type, base64 }) => {
      const dt = new DataTransfer();
      const bytes = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
      dt.items.add(new File([bytes], name, { type }));
      return dt;
    },
    { name: file.name, type: file.mimeType, base64: file.buffer.toString('base64') },
  );
}
