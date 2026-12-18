/**
 * Documents through the real UI against the full stack (API, SQL Server, local object storage): upload of PDF, DOCX and
 * TXT with a byte-equal download, Arabic and hostile file names, every rejection path (client pre-check and the server's
 * 413/415/422), duplicates, versions, optimistic concurrency between two browser contexts, delete, roles, drag and drop,
 * cancel/retry, the live region, the failed-uploads toggle, RTL/German layout and axe scans (including colour contrast,
 * which jsdom cannot check). Verified in Chromium only: the object-URL download is not exercised in Safari/Firefox
 * (docs/FRONTEND.md "Safari note"). Test data comes from the admin API; the owner is the admin chain (`adminPage`),
 * other roles use `newUser()` + `asUser()` (no UI sign-in in this file).
 */
import { Locator, Page, Request } from '@playwright/test';
import { expectNoSeriousViolations } from './support/axe';
import { collectConsoleErrors } from './support/console';
import {
  dataTransferWith,
  downloadFrom,
  dropzoneInput,
  expectUploaded,
  openDocuments,
  queueItem,
  rowFor,
  rows,
  uploadViaUi,
} from './support/documents';
import {
  MB,
  TestFile,
  docxFile,
  emptyFile,
  executableAs,
  formatSize,
  pdfFile,
  textOfSize,
  txtFile,
} from './support/files';
import { expect, test } from './support/fixtures';
import { Lang, gotoSignedIn, leaveEnglishForNextTest, switchLanguage, t } from './support/ui';
import { uniqueSuffix } from './support/unique';

const snackbar = (page: Page, key: string, lang: Lang = 'en') =>
  page.getByText(t(lang, key), { exact: true }).filter({ visible: true }).first();

/** Names with a unique stem: titles default to the file name without its extension. */
function names() {
  const s = uniqueSuffix();
  return { pdf: `report-${s}.pdf`, docx: `memo-${s}.docx`, txt: `notes-${s}.txt`, s };
}

/** Upload and replace requests the page sends from now on. */
const uploadRequests = (page: Page): Request[] => {
  const seen: Request[] = [];
  page.on('request', (r) => {
    if (r.method() === 'POST' && /\/documents(\/[^/]+\/versions)?$/.test(new URL(r.url()).pathname))
      seen.push(r);
  });
  return seen;
};

async function expectSignedIn(page: Page): Promise<void> {
  await expect(page.getByRole('button', { name: t('en', 'user.menu') })).toBeVisible();
}

test.describe('documents: upload and download', () => {
  test('Upload_PdfDocxTxt_ListWithTypeSizeStatusAndByteEqualDownloads', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Upload KB');
    const n = names();
    const files = [pdfFile(n.pdf), docxFile(n.docx), txtFile(n.txt)];
    await openDocuments(page, kb);
    await expect(page.getByTestId('empty-state')).toContainText(t('en', 'documents.empty'));

    await uploadViaUi(page, ...files);
    await expectUploaded(page, ...files);

    await expect(rows(page)).toHaveCount(3);
    for (const [file, type] of [
      [files[0], 'PDF'],
      [files[1], 'DOCX'],
      [files[2], 'TXT'],
    ] as const) {
      const row = rowFor(page, file.name.replace(/\.[^.]+$/, ''));
      await expect(row).toHaveCount(1);
      await expect(row.getByTestId('status-chip')).toHaveText(t('en', 'documents.status.Uploaded'));
      await expect(row.locator('.chip.type')).toHaveText(type);
      await expect(row).toContainText(formatSize(file.buffer.length, 'en'));
      await expect(row).toContainText('v1');
      const saved = await downloadFrom(page, row.getByTestId('download'));
      expect(saved.name).toBe(file.name);
      expect(saved.bytes.equals(file.buffer), `${file.name} downloads byte for byte`).toBe(true);
    }
    await expectSignedIn(page);
  });

  test('Upload_ArabicFileName_ShowsRtlTextAndDownloadsWithTheSameName', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Arabic name KB');
    const file = txtFile(`تقرير-الميزانية-${uniqueSuffix()}.txt`, 'محتوى عربي\n');
    await openDocuments(page, kb);
    await uploadViaUi(page, file);
    await expectUploaded(page, file);

    const row = rows(page).first();
    // The name sits in a <bdi>, so it keeps its own direction inside any surrounding text.
    await expect(row.locator('bdi.file')).toHaveText(file.name);
    await expect(row.locator('bdi.title')).toHaveText(file.name.replace(/\.txt$/, ''));
    const saved = await downloadFrom(page, row.getByTestId('download'));
    expect(saved.name).toBe(file.name);
    expect(saved.bytes.equals(file.buffer)).toBe(true);
    await expectSignedIn(page);
  });

  test('FileName_HtmlAndBidiOverrides_RenderAsTextWithoutScriptOrMarkup', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Hostile name KB');
    const hostile = `<img src=x onerror=alert(1)>-${uniqueSuffix()}`;
    const dialogs: string[] = [];
    page.on('dialog', (d) => {
      dialogs.push(d.message());
      void d.dismiss();
    });
    await adminApi.uploadDocument(kb.id, txtFile(`${hostile}.txt`), { title: hostile });
    // A right-to-left override could make `...fdp.exe`-style names read backwards; the server strips it.
    await adminApi.uploadDocument(kb.id, txtFile(`${uniqueSuffix()}‮fdp.txt`));
    await openDocuments(page, kb);

    await expect(rows(page)).toHaveCount(2);
    await expect(rowFor(page, hostile).locator('bdi.title')).toHaveText(hostile);
    await expect(page.locator('main img, main script, main b')).toHaveCount(0);
    expect(await page.getByRole('main').innerText()).not.toMatch(/[‪-‮⁦-⁩]/);
    expect(dialogs).toEqual([]);
    await expectSignedIn(page);
  });

  test('Upload_AnnouncesTheResultInTheLiveRegion', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Live region KB');
    const ok = txtFile(`live-${uniqueSuffix()}.txt`);
    const bad = executableAs(`bad-${uniqueSuffix()}.pdf`);
    await openDocuments(page, kb);
    const live = page.getByTestId('upload-live');
    await expect(live).toHaveAttribute('role', 'status');
    await expect(live).toHaveAttribute('aria-live', 'polite');

    await uploadViaUi(page, ok);
    await expect(live).toContainText(ok.name);
    await expect(live).toContainText(/uploaded/);
    await uploadViaUi(page, bad);
    await expect(live).toContainText(bad.name);
    await expect(live).toContainText(/failed/);
    await expectSignedIn(page);
  });

  test('Upload_Picker_IsKeyboardOperable', async ({ adminPage: page, adminApi, kbFactory }) => {
    const kb = await kbFactory.create(adminApi, 'Keyboard KB');
    const file = txtFile(`keys-${uniqueSuffix()}.txt`);
    await openDocuments(page, kb);
    const choose = page.getByTestId('choose-files');
    await expect(choose).toHaveAccessibleDescription(t('en', 'documents.dropzone.limits'));
    await choose.focus();
    const chooser = page.waitForEvent('filechooser');
    await page.keyboard.press('Enter');
    await (await chooser).setFiles(file);
    await expectUploaded(page, file);
    await expect(rows(page)).toHaveCount(1);
    await expectSignedIn(page);
  });
});

test.describe('documents: rejections', () => {
  test('Upload_ExecutableRenamedPdf_IsRejectedByContentAndLeavesAFailedEntry', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Spoof KB');
    const spoof = executableAs(`invoice-${uniqueSuffix()}.pdf`, 'application/pdf');
    await openDocuments(page, kb);
    await uploadViaUi(page, spoof);

    const item = queueItem(page, spoof.name);
    await expect(item).toHaveAttribute('data-status', 'error');
    await expect(item.getByRole('alert')).toContainText(t('en', 'documents.error.contentMismatch'));
    await expect(item.getByTestId('retry-upload')).toHaveCount(0); // the same bytes would be rejected again

    // The server kept an empty Failed entry; hidden by default, one click away, and deletable.
    const notice = page.getByTestId('failed-notice');
    await expect(notice).toContainText(t('en', 'documents.failed.hidden.one', { count: '1' }));
    await expect(rows(page)).toHaveCount(0);
    await page.getByTestId('show-failed').getByRole('checkbox').check();
    await expect(notice).toContainText(t('en', 'documents.failed.shown.one', { count: '1' }));
    const row = rows(page).first();
    await expect(row.getByTestId('status-chip')).toHaveText(t('en', 'documents.status.Failed'));
    await expect(row.getByTestId('download')).toHaveCount(0);
    await expect(row.getByTestId('versions')).toHaveCount(0);
    await row.getByTestId('delete').click();
    await page.getByTestId('confirm-yes').click();
    await expect(snackbar(page, 'documents.deleted')).toBeVisible();
    await expect(page.getByTestId('failed-notice')).toHaveCount(0);
    await expect(rows(page)).toHaveCount(0);
    await expectSignedIn(page);
  });

  test('Server_RejectsSpoofedTypesAndBadContent_WithTheRightProblemTypeAndCode', async ({
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Server rejections KB');
    const problem = async (file: TestFile) => {
      const res = await adminApi.tryUpload(kb.id, file);
      return { status: res.status, body: JSON.parse(res.body) as Record<string, unknown> };
    };

    const mismatch = await problem(executableAs(`x-${uniqueSuffix()}.pdf`));
    expect(mismatch.status).toBe(415);
    expect(mismatch.body).toMatchObject({ code: 'content_mismatch' });
    expect(String(mismatch.body['type'])).toContain('unsupported-media-type');

    const wrongExtension = await problem(
      executableAs(`x-${uniqueSuffix()}.exe`, 'application/pdf'),
    );
    expect(wrongExtension.status).toBe(415);
    expect(wrongExtension.body).toMatchObject({ code: 'unsupported_type' });

    const empty = await problem(emptyFile(`empty-${uniqueSuffix()}.txt`));
    expect(empty.status).toBe(422);
    expect(empty.body).toMatchObject({ code: 'empty' });
    expect(String(empty.body['type'])).toContain('file-rejected');

    const notUtf8 = await problem({
      name: `bin-${uniqueSuffix()}.txt`,
      mimeType: 'text/plain',
      buffer: Buffer.from([0xff, 0xfe, 0xfd, 0xc3, 0x28]),
    });
    expect(notUtf8.status).toBe(422);
    expect(notUtf8.body).toMatchObject({ code: 'corrupt' });

    // One byte over the cap: the server stops reading at the cap and answers 413 (a much larger body would make the
    // dev proxy reset the connection while the API replies early; production nginx caps the body itself).
    const tooLarge = await problem(textOfSize(`huge-${uniqueSuffix()}.txt`, 25 * MB + 1));
    expect(tooLarge.status).toBe(413);
    expect(tooLarge.body).toMatchObject({ code: 'too_large' });
    expect(String(tooLarge.body['type'])).toContain('payload-too-large');

    // A lying part content type changes nothing: the stored type comes from the bytes.
    const pdf = pdfFile(`typed-${uniqueSuffix()}.pdf`);
    const accepted = await adminApi.uploadDocument(kb.id, { ...pdf, mimeType: 'text/html' });
    expect(accepted.currentVersion?.contentType).toBe('application/pdf');
  });

  test('Upload_EmptyAndOversizeFiles_AreStoppedByTheClientPrecheckWithoutARequest', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Precheck KB');
    const empty = emptyFile(`empty-${uniqueSuffix()}.txt`);
    const big = textOfSize(`big-${uniqueSuffix()}.txt`, 26 * MB);
    const wrong = executableAs(`tool-${uniqueSuffix()}.exe`, 'application/octet-stream');
    await openDocuments(page, kb);
    const sent = uploadRequests(page);

    await uploadViaUi(page, empty, big, wrong);

    await expect(queueItem(page, empty.name).getByRole('alert')).toContainText(
      t('en', 'documents.precheck.empty'),
    );
    await expect(queueItem(page, big.name).getByRole('alert')).toContainText(
      t('en', 'documents.precheck.tooLarge'),
    );
    await expect(queueItem(page, wrong.name).getByRole('alert')).toContainText(
      t('en', 'documents.precheck.type'),
    );
    expect(sent, 'nothing was sent to the server').toHaveLength(0);
    expect((await adminApi.listDocuments(kb.id, true)).items).toHaveLength(0);
    await expectSignedIn(page);
  });

  test('Upload_ServerSideTooLarge_ShowsTheTranslated413Message', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    // A Word package that passes the client pre-check (a few hundred bytes) but declares more than 200 MB of content:
    // the server answers 413 payload-too-large (the same problem type as the byte cap).
    const kb = await kbFactory.create(adminApi, 'Declared size KB');
    const bomb = docxFile(`bomb-${uniqueSuffix()}.docx`, 'x', { declaredDocumentSize: 300 * MB });
    await openDocuments(page, kb);
    const response = page.waitForResponse(
      (r) => r.request().method() === 'POST' && r.url().endsWith('/documents'),
    );

    await uploadViaUi(page, bomb);

    expect((await response).status()).toBe(413);
    const item = queueItem(page, bomb.name);
    await expect(item.getByRole('alert')).toContainText(t('en', 'documents.error.tooLarge'));
    await expect(item.getByTestId('retry-upload')).toHaveCount(0);
    await expectSignedIn(page);
  });

  test('Upload_DuplicateContent_Shows409MessageWithALinkToTheExistingDocument', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Duplicate KB');
    const original = txtFile(`original-${uniqueSuffix()}.txt`, `same bytes ${uniqueSuffix()}\n`);
    const copy = { ...original, name: `copy-${uniqueSuffix()}.txt` };
    const existing = await adminApi.uploadDocument(kb.id, original);
    await openDocuments(page, kb);

    await uploadViaUi(page, copy);

    const item = queueItem(page, copy.name);
    await expect(item.getByRole('alert')).toContainText(t('en', 'documents.error.duplicate'));
    await expect(rows(page)).toHaveCount(1);
    await item.getByTestId('open-existing').click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toContainText(t('en', 'documents.versions.title'));
    await expect(dialog.getByTestId('version-row')).toHaveCount(1);
    await expect(dialog.getByTestId('version-row')).toContainText(
      existing.currentVersion!.originalFileName,
    );
    await expectSignedIn(page);
  });
});

test.describe('documents: versions, rename, delete', () => {
  test('Replace_CreatesVersion2_HistoryListsBothAndBothDownload', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Replace KB');
    const n = names();
    const v1 = pdfFile(n.pdf);
    const v2 = pdfFile(`${n.s}-second.pdf`);
    const v3 = txtFile(`${n.s}-third.txt`);
    const doc = await adminApi.uploadDocument(kb.id, v1);
    await openDocuments(page, kb);
    const row = rowFor(page, doc.title);
    await expect(row).toContainText('v1');

    await row.getByTestId('replace-input').setInputFiles(v2);

    await expect(queueItem(page, v2.name)).toHaveAttribute('data-status', 'done');
    await expect(row).toContainText('v2');
    await expect(rows(page)).toHaveCount(1);
    const latest = await downloadFrom(page, row.getByTestId('download'));
    expect(latest.bytes.equals(v2.buffer)).toBe(true);

    await row.getByTestId('versions').click();
    const dialog = page.getByRole('dialog');
    const versionRows = dialog.getByTestId('version-row');
    await expect(versionRows).toHaveCount(2);
    await expect(versionRows.nth(0)).toContainText('v2');
    await expect(versionRows.nth(0)).toContainText(t('en', 'documents.versions.current'));
    await expect(versionRows.nth(1)).toContainText('v1');
    const old = await downloadFrom(page, versionRows.nth(1).getByTestId('download-version'));
    expect(old.name).toBe(v1.name);
    expect(old.bytes.equals(v1.buffer)).toBe(true);
    const current = await downloadFrom(page, versionRows.nth(0).getByTestId('download-version'));
    expect(current.bytes.equals(v2.buffer)).toBe(true);

    // A third version straight from the history dialog (another type, same document).
    await dialog.locator('input[type=file]').setInputFiles(v3);
    await expect(queueItem(page, v3.name)).toHaveAttribute('data-status', 'done');
    await expect(row).toContainText('v3');
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await row.getByTestId('versions').click();
    await expect(page.getByRole('dialog').getByTestId('version-row')).toHaveCount(3);
    await expectSignedIn(page);
  });

  test('Rename_WithAStaleEtag_ShowsTheChangedBannerAndReloadRecovers', async ({
    adminPage: page,
    adminApi,
    kbFactory,
    newUser,
    asUser,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Stale rename KB');
    const editor = await newUser();
    await adminApi.addMember(kb.id, editor.id, 'Editor');
    const doc = await adminApi.uploadDocument(kb.id, txtFile(`shared-${uniqueSuffix()}.txt`));
    const other = await asUser(editor); // a second browser context, another user
    const ownerTitle = `Owner title ${uniqueSuffix()}`;
    const editorTitle = `Editor title ${uniqueSuffix()}`;

    const rename = async (p: Page, from: string, to: string) => {
      await rowFor(p, from).getByTestId('rename').click();
      const dialog = p.getByRole('dialog', { name: t('en', 'documents.rename.title') });
      await dialog.getByLabel(t('en', 'documents.rename.label')).fill(to);
      await dialog.getByTestId('rename-save').click();
    };

    await openDocuments(page, kb); // loaded before the other context renames: its ETag is stale afterwards
    await openDocuments(other, kb);
    await rename(other, doc.title, editorTitle);
    await expect(snackbar(other, 'documents.renamed')).toBeVisible();
    await expect(rowFor(other, editorTitle)).toBeVisible();

    await rename(page, doc.title, ownerTitle);

    const banner = page.getByTestId('changed-banner');
    await expect(banner).toContainText(t('en', 'documents.changedElsewhere'));
    await expect(rowFor(page, doc.title)).toBeVisible(); // nothing was overwritten
    await page.getByTestId('reload').click();
    await expect(banner).toHaveCount(0);
    await expect(rowFor(page, editorTitle)).toBeVisible();
    await rename(page, editorTitle, ownerTitle);
    await expect(snackbar(page, 'documents.renamed')).toBeVisible();
    await expect(rowFor(page, ownerTitle)).toBeVisible();
    await expectSignedIn(page);
  });

  test('Delete_AsksForConfirmation_ThenTheDocumentAndItsFilesAreGone', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Delete KB');
    const file = txtFile(`delete-${uniqueSuffix()}.txt`);
    const doc = await adminApi.uploadDocument(kb.id, file);
    const keep = await adminApi.uploadDocument(kb.id, txtFile(`keep-${uniqueSuffix()}.txt`));
    await openDocuments(page, kb);
    const row = rowFor(page, doc.title);

    await row.getByTestId('delete').click();
    const dialog = page.getByRole('dialog', { name: t('en', 'documents.delete.title') });
    await expect(dialog).toContainText(doc.title);
    await dialog.getByTestId('confirm-no').click();
    await expect(dialog).toHaveCount(0);
    await expect(row).toBeVisible(); // cancelling deletes nothing

    await row.getByTestId('delete').click();
    await page.getByTestId('confirm-yes').click();
    await expect(snackbar(page, 'documents.deleted')).toBeVisible();
    await expect(row).toHaveCount(0);
    await expect(rowFor(page, keep.title)).toBeVisible();

    // Soft delete is immediate for every caller: details, content and the list answer 404 / omit it. (The files are
    // removed after the retention window by the purge service, covered by the backend integration tests.)
    const base = `/api/knowledge-bases/${kb.id}/documents/${doc.id}`;
    expect(await adminApi.status('GET', base)).toBe(404);
    expect(await adminApi.status('GET', `${base}/versions/${doc.currentVersionId}/content`)).toBe(
      404,
    );
    expect((await adminApi.listDocuments(kb.id)).items.map((d) => d.id)).toEqual([keep.id]);
    // The same bytes can be uploaded again: a deleted document does not block the duplicate check.
    await uploadViaUi(page, file);
    await expectUploaded(page, file);
    await expect(rows(page)).toHaveCount(2);
    await expectSignedIn(page);
  });
});

test.describe('documents: access', () => {
  test('Viewer_SeesNoMutationControls_CanDownload_AndTheApiRefusesMutations', async ({
    adminApi,
    kbFactory,
    newUser,
    asUser,
    apiAs,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Viewer KB');
    const viewer = await newUser();
    await adminApi.addMember(kb.id, viewer.id, 'Viewer');
    const file = pdfFile(`readonly-${uniqueSuffix()}.pdf`);
    const doc = await adminApi.uploadDocument(kb.id, file);
    const page = await asUser(viewer);
    await openDocuments(page, kb);
    const sent = uploadRequests(page);

    await expect(page.getByTestId('viewer-hint')).toContainText(t('en', 'documents.viewerHint'));
    await expect(rows(page)).toHaveCount(1);
    for (const hook of [
      'dropzone',
      'choose-files',
      'replace',
      'rename',
      'delete',
      'replace-input',
    ]) {
      await expect(page.getByTestId(hook), hook).toHaveCount(0);
    }
    await expect(page.locator('input[type=file]')).toHaveCount(0);
    const saved = await downloadFrom(page, rows(page).first().getByTestId('download'));
    expect(saved.bytes.equals(file.buffer)).toBe(true);
    await rows(page).first().getByTestId('versions').click();
    await expect(page.getByTestId('version-row')).toHaveCount(1);
    await expect(page.getByTestId('replace-version')).toHaveCount(0);
    await page.keyboard.press('Escape');

    // A file dropped anywhere queues nothing: a viewer has no drop target and no queue.
    const dt = await dataTransferWith(page, txtFile(`dropped-${uniqueSuffix()}.txt`));
    await page.getByRole('main').dispatchEvent('drop', { dataTransfer: dt });
    await expect(page.getByTestId('queue-item')).toHaveCount(0);
    expect(sent).toHaveLength(0);

    // The API refuses the same operations regardless of the UI.
    const api = await apiAs(viewer);
    const base = `/api/knowledge-bases/${kb.id}/documents`;
    expect((await api.tryUpload(kb.id, txtFile(`v-${uniqueSuffix()}.txt`))).status).toBe(403);
    expect(await api.status('PATCH', `${base}/${doc.id}`, { title: 'x' })).toBe(403);
    expect(await api.status('DELETE', `${base}/${doc.id}`)).toBe(403);
    expect(await api.status('GET', `${base}/${doc.id}`)).toBe(200);
    expect((await adminApi.listDocuments(kb.id)).items).toHaveLength(1);
  });

  test('NonMember_GetsTheSameNotFoundAsAnUnknownKnowledgeBase_AndTheApiHidesTheDocuments', async ({
    adminApi,
    kbFactory,
    newUser,
    asUser,
    apiAs,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Private docs KB');
    const doc = await adminApi.uploadDocument(kb.id, txtFile(`secret-${uniqueSuffix()}.txt`));
    const outsider = await newUser();
    const page = await asUser(outsider);

    await gotoSignedIn(page, `/knowledge-bases/${kb.id}`);
    await expect(
      page.getByRole('heading', { level: 1, name: t('en', 'notFound.heading') }),
    ).toBeVisible();
    await expect(page.getByRole('tab', { name: t('en', 'kb.detail.tabs.documents') })).toHaveCount(
      0,
    );
    expect(await page.getByRole('main').innerText()).not.toContain(doc.title);

    const api = await apiAs(outsider);
    const base = `/api/knowledge-bases/${kb.id}/documents`;
    expect(await api.status('GET', base)).toBe(404);
    expect(await api.status('GET', `${base}/${doc.id}`)).toBe(404);
    expect(
      await api.status('GET', `${base}/${doc.id}/versions/${doc.currentVersionId}/content`),
    ).toBe(404);
    expect((await api.tryUpload(kb.id, txtFile(`o-${uniqueSuffix()}.txt`))).status).toBe(404);
    expect(await api.status('DELETE', `${base}/${doc.id}`)).toBe(404);
  });
});

test.describe('documents: queue behaviour', () => {
  test('Cancel_MidUpload_ShowsProgressThenLeavesNoDocument_AndANewUploadStillWorks', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Cancel KB');
    const slow = textOfSize(`slow-${uniqueSuffix()}.txt`, 6 * MB);
    const after = txtFile(`after-${uniqueSuffix()}.txt`);
    await openDocuments(page, kb);
    // Throttle the upload so progress is observable (Chromium DevTools protocol; no timers involved).
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('Network.enable');
    await cdp.send('Network.emulateNetworkConditions', {
      offline: false,
      latency: 0,
      downloadThroughput: -1,
      uploadThroughput: 1 * MB,
    });

    await dropzoneInput(page).setInputFiles(slow);
    const item = queueItem(page, slow.name);
    const bar = item.getByRole('progressbar');
    await expect(item).toHaveAttribute('data-status', 'uploading');
    await expect(bar).toHaveAttribute('aria-label', /.+/);
    await expect(bar).toHaveAttribute('aria-valuenow', /^([1-9]|[1-8]\d)$/); // started, not finished
    await item.getByTestId('cancel-upload').click();
    await expect(item).toHaveAttribute('data-status', 'cancelled');
    await expect(bar).toHaveCount(0);
    await cdp.send('Network.emulateNetworkConditions', {
      offline: false,
      latency: 0,
      downloadThroughput: -1,
      uploadThroughput: -1,
    });

    // Nothing was stored: no document, and the aborted request leaves no usable entry.
    await expect.poll(async () => (await adminApi.listDocuments(kb.id)).totalCount).toBe(0);
    await expect(rows(page)).toHaveCount(0);
    await item.getByTestId('dismiss-upload').click();
    await expect(item).toHaveCount(0);

    await uploadViaUi(page, after);
    await expectUploaded(page, after);
    await expect(rows(page)).toHaveCount(1);
    await expectSignedIn(page);
  });

  test('Retry_AfterANetworkFailure_UploadsTheSameFile', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Retry KB');
    const file = pdfFile(`retry-${uniqueSuffix()}.pdf`);
    await openDocuments(page, kb);
    let failNext = true;
    await page.route(/\/api\/knowledge-bases\/[^/]+\/documents$/, async (route) => {
      if (route.request().method() === 'POST' && failNext) {
        failNext = false;
        await route.abort('connectionreset');
      } else await route.fallback();
    });

    await uploadViaUi(page, file);

    const item = queueItem(page, file.name);
    await expect(item).toHaveAttribute('data-status', 'error');
    await expect(item.getByRole('alert')).toContainText(t('en', 'errors.network'));
    await expect(rows(page)).toHaveCount(0);
    await item.getByTestId('retry-upload').click();
    await expect(item).toHaveAttribute('data-status', 'done');
    await expect(rows(page)).toHaveCount(1);
    await expect(page.getByTestId('upload-live')).toContainText(/uploaded/);
    await expectSignedIn(page);
  });

  test('Upload_WhenTheTokenRefreshFailsBeforeStart_NothingIsSent_AndRetrySucceeds', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Refresh failure KB');
    const file = txtFile(`token-${uniqueSuffix()}.txt`);
    let mode: 'near-expiry' | 'fail' | 'pass' = 'near-expiry';
    // The session restore answers with a token that looks nearly expired, so the upload has to refresh first.
    await page.route('**/api/auth/refresh', async (route) => {
      if (mode === 'fail')
        return route.fulfill({ status: 503, contentType: 'application/json', body: '{}' });
      const response = await route.fetch();
      if (mode !== 'near-expiry') return route.fulfill({ response });
      const body = (await response.json()) as { expiresAtUtc: string };
      body.expiresAtUtc = new Date(Date.now() + 20_000).toISOString();
      mode = 'fail';
      return route.fulfill({ response, json: body });
    });
    await openDocuments(page, kb);
    const sent = uploadRequests(page);

    await uploadViaUi(page, file);

    const item = queueItem(page, file.name);
    await expect(item).toHaveAttribute('data-status', 'error');
    await expect(item.getByRole('alert')).toBeVisible();
    expect(sent, 'no upload (and no duplicate) was sent with an unusable token').toHaveLength(0);
    await expectSignedIn(page); // a failed refresh for an upload does not sign the user out
    mode = 'pass';
    await item.getByTestId('retry-upload').click();
    await expect(item).toHaveAttribute('data-status', 'done');
    expect(sent).toHaveLength(1);
    await expect(rows(page)).toHaveCount(1);
  });

  test('DragAndDrop_OverTheZone_HighlightsAndQueuesTheFile', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Drop KB');
    const file = txtFile(`dropped-${uniqueSuffix()}.txt`);
    await openDocuments(page, kb);
    const zone = page.getByTestId('dropzone');
    const dt = await dataTransferWith(page, file);

    await zone.dispatchEvent('dragenter', { dataTransfer: dt });
    await zone.dispatchEvent('dragover', { dataTransfer: dt });
    await expect(zone).toHaveClass(/\bover\b/);
    await zone.dispatchEvent('dragleave', { dataTransfer: dt });
    await expect(zone).not.toHaveClass(/\bover\b/);
    await zone.dispatchEvent('dragenter', { dataTransfer: dt });
    await zone.dispatchEvent('drop', { dataTransfer: dt });

    await expect(zone).not.toHaveClass(/\bover\b/);
    await expectUploaded(page, file);
    await expect(rows(page)).toHaveCount(1);
    await expectSignedIn(page);
  });

  test('DragAndDrop_OutsideTheZone_IsCancelledSoTheBrowserDoesNotNavigateAway', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Stray drop KB');
    await openDocuments(page, kb);
    const url = page.url();
    const sent = uploadRequests(page);
    await page.evaluate(() => {
      // Bubbles to window after the app's document listeners: records what the app did with each event.
      const w = window as unknown as { __prevented: Record<string, boolean> };
      w.__prevented = {};
      for (const type of ['dragover', 'drop'])
        window.addEventListener(type, (e) => (w.__prevented[type] = e.defaultPrevented));
    });
    const dt = await dataTransferWith(page, txtFile(`stray-${uniqueSuffix()}.txt`));
    const heading = page.getByRole('heading', { level: 2, name: t('en', 'documents.heading') });

    await heading.dispatchEvent('dragover', { dataTransfer: dt });
    await heading.dispatchEvent('drop', { dataTransfer: dt });

    expect(
      await page.evaluate(() => (window as unknown as { __prevented: unknown }).__prevented),
    ).toEqual({ dragover: true, drop: true });
    expect(page.url()).toBe(url);
    await expect(page.getByTestId('queue-item')).toHaveCount(0); // not uploaded either
    expect(sent).toHaveLength(0);
    await expectSignedIn(page);
  });
});

/** Visible text controls inside `scope` whose content is wider than their box (clipped or overflowing label). */
function clippedControls(scope: Locator): Promise<string[]> {
  return scope.evaluate((root) =>
    Array.from(root.querySelectorAll<HTMLElement>('button, a, .chip'))
      .filter((el) => !el.classList.contains('mat-mdc-icon-button') && !!el.textContent?.trim())
      .filter((el) => el.offsetParent !== null && el.clientWidth > 0)
      .filter((el) => el.scrollWidth > el.clientWidth + 1) // 1 px: sub-pixel rounding of Material buttons
      .map(
        (el) =>
          `${el.tagName.toLowerCase()} "${el.textContent?.trim()}" ${el.scrollWidth}>${el.clientWidth}`,
      ),
  );
}

test.describe('documents: languages and layout', () => {
  test('Arabic_RendersTheTabRightToLeft_WithTranslatedStrings_AndMirroredColumns', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'RTL KB');
    const file = txtFile(`تقرير-${uniqueSuffix()}.txt`);
    const doc = await adminApi.uploadDocument(kb.id, file);
    await openDocuments(page, kb);
    await switchLanguage(page, 'en', 'ar');
    await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');

    await expect(
      page.getByRole('heading', { level: 2, name: t('ar', 'documents.heading') }),
    ).toBeVisible();
    await expect(page.getByTestId('choose-files')).toHaveText(t('ar', 'documents.dropzone.choose'));
    const row = rows(page).first();
    await expect(row.getByTestId('status-chip')).toHaveText(t('ar', 'documents.status.Uploaded'));
    await expect(row.locator('bdi.title')).toHaveText(doc.title);
    await expect(row).toContainText(formatSize(file.buffer.length, 'ar'));
    // Mirrored: the title column starts at the right edge and the actions are at the left.
    const titleHeader = await page
      .getByRole('columnheader', { name: t('ar', 'documents.columns.title') })
      .boundingBox();
    const actions = await row.getByTestId('download').boundingBox();
    expect(titleHeader!.x).toBeGreaterThan(actions!.x);
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= document.documentElement.clientWidth,
      ),
      'no horizontal page overflow',
    ).toBe(true);
    expect(await clippedControls(page.getByRole('main'))).toEqual([]);

    const saved = await downloadFrom(page, row.getByTestId('download'));
    expect(saved.name).toBe(file.name);
    await leaveEnglishForNextTest(page);
  });

  test('German_LongLabels_AreNotClippedOnTheTabOrInTheDialogs', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'DE KB');
    const doc = await adminApi.uploadDocument(kb.id, pdfFile(`bericht-${uniqueSuffix()}.pdf`));
    await adminApi.tryUpload(kb.id, executableAs(`kaputt-${uniqueSuffix()}.pdf`)); // leaves a failed entry
    await openDocuments(page, kb);
    await switchLanguage(page, 'en', 'de');

    await expect(
      page.getByRole('heading', { level: 2, name: t('de', 'documents.heading') }),
    ).toBeVisible();
    await expect(page.getByTestId('choose-files')).toHaveText(t('de', 'documents.dropzone.choose'));
    await expect(rows(page).first().getByTestId('status-chip')).toHaveText(
      t('de', 'documents.status.Uploaded'),
    );
    await expect(page.getByTestId('failed-notice')).toContainText(
      t('de', 'documents.failed.hidden.one', { count: '1' }),
    );
    expect(await clippedControls(page.getByRole('main')), 'documents tab (de)').toEqual([]);
    await rowFor(page, doc.title).getByTestId('versions').click();
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByTestId('version-row')).toHaveCount(1);
    expect(await clippedControls(dialog), 'versions dialog (de)').toEqual([]);
    await page.keyboard.press('Escape');
    await leaveEnglishForNextTest(page);
  });
});

test.describe('documents: accessibility', () => {
  for (const lang of ['en', 'ar'] as const) {
    test(`Axe_DocumentsTab_NoSeriousOrCriticalViolations_${lang}`, async ({
      adminPage: page,
      adminApi,
      kbFactory,
    }) => {
      const kb = await kbFactory.create(adminApi, 'Axe docs KB');
      await adminApi.uploadDocument(kb.id, pdfFile(`axe-${uniqueSuffix()}.pdf`));
      await adminApi.uploadDocument(kb.id, txtFile(`axe-${uniqueSuffix()}.txt`));
      await adminApi.tryUpload(kb.id, executableAs(`axe-bad-${uniqueSuffix()}.pdf`)); // a failed entry for the notice
      await openDocuments(page, kb);
      if (lang !== 'en') await switchLanguage(page, 'en', lang);
      await expect(page.getByTestId('failed-notice')).toBeVisible();

      // The queue with errors, then the list with the notice, rows and paginator.
      await uploadViaUi(
        page,
        executableAs(`axe-spoof-${uniqueSuffix()}.pdf`),
        emptyFile(`axe-empty-${uniqueSuffix()}.txt`),
      );
      await expect(page.getByTestId('queue-item').first().getByRole('alert')).toBeVisible();
      await expectNoSeriousViolations(page, `documents tab with queue (${lang})`);

      await page.getByTestId('show-failed').getByRole('checkbox').check();
      await expect(page.getByTestId('failed-notice')).toContainText(
        t(lang, `documents.failed.shown.${new Intl.PluralRules(lang).select(2)}`, { count: '2' }),
      );
      await expectNoSeriousViolations(page, `documents tab with failed rows (${lang})`);

      await rows(page)
        .filter({ has: page.getByTestId('versions') })
        .first()
        .getByTestId('versions')
        .click();
      await expect(page.getByRole('dialog').getByTestId('version-row').first()).toBeVisible();
      await expectNoSeriousViolations(page, `versions dialog (${lang})`);
      await page.keyboard.press('Escape');
      await expect(page.getByRole('dialog')).toHaveCount(0);

      await page.getByTestId('delete').first().click();
      await expect(page.getByRole('dialog')).toBeVisible();
      await expectNoSeriousViolations(page, `delete confirmation (${lang})`);
      await page.getByTestId('confirm-no').click();
      await leaveEnglishForNextTest(page);
    });
  }

  test('Axe_DocumentsTab_AsViewer_NoSeriousOrCriticalViolations', async ({
    adminApi,
    kbFactory,
    newUser,
    asUser,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Axe viewer KB');
    const viewer = await newUser();
    await adminApi.addMember(kb.id, viewer.id, 'Viewer');
    await adminApi.uploadDocument(kb.id, docxFile(`axe-${uniqueSuffix()}.docx`));
    const page = await asUser(viewer);
    await openDocuments(page, kb);
    await expect(rows(page)).toHaveCount(1);
    await expectNoSeriousViolations(page, 'documents tab (viewer)');
  });
});

test.describe('documents: console', () => {
  test('DocumentsTab_FullFlow_LogsNoConsoleErrors', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Console KB');
    const errors = collectConsoleErrors(page);
    const file = txtFile(`console-${uniqueSuffix()}.txt`);
    await openDocuments(page, kb);
    await uploadViaUi(page, file);
    await expectUploaded(page, file);
    await rows(page).first().getByTestId('versions').click();
    await expect(page.getByRole('dialog').getByTestId('version-row')).toHaveCount(1);
    await page.keyboard.press('Escape');
    await downloadFrom(page, rows(page).first().getByTestId('download'));
    expect(errors.unexpected()).toEqual([]);
  });
});

test.describe('documents: phone', () => {
  test('Documents_OnAPhone_UploadFitsTheViewportAndRowsStayReachable @mobile', async ({
    adminPage: page,
    adminApi,
    kbFactory,
  }) => {
    const kb = await kbFactory.create(adminApi, 'Phone KB');
    const file = txtFile(`phone-${uniqueSuffix()}.txt`);
    await openDocuments(page, kb);
    await uploadViaUi(page, file);
    await expectUploaded(page, file);

    const row = rows(page).first();
    await expect(row).toBeVisible();
    await expect(row.getByTestId('status-chip')).toHaveText(t('en', 'documents.status.Uploaded'));
    await row.getByTestId('download').scrollIntoViewIfNeeded();
    await expect(row.getByTestId('download')).toBeVisible();
    // The table scrolls inside its own wrapper; the page itself must not scroll sideways.
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= document.documentElement.clientWidth,
      ),
    ).toBe(true);
    await expect(page.getByTestId('choose-files')).toBeInViewport();
    await expectSignedIn(page);
  });
});
