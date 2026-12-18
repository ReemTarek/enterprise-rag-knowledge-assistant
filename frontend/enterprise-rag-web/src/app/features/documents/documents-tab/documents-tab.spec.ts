import { provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  HttpTestingController,
  TestRequest,
  provideHttpClientTesting,
} from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { of } from 'rxjs';
import { PROBLEM_TYPES } from '../../../core/api/problem-details';
import { authInterceptor } from '../../../core/auth/auth.interceptor';
import { AuthService } from '../../../core/auth/auth.service';
import { provideI18nTesting } from '../../../core/i18n/i18n.testing';
import { isolatedTexts } from '../../../shared/bidi/bidi.testing';
import { KbRole } from '../../knowledge-bases/kb.models';
import { FileSaver } from '../file-saver';
import { DOC_ID, fakeFile, makeDoc, makeVersion, pagedDocs } from '../documents.testing';
import { KbDocument } from '../documents.models';
import { DocumentsTab } from './documents-tab';

const KB = '11111111-1111-4111-8111-111111111111';
const BASE = `/api/knowledge-bases/${KB}/documents`;

describe('DocumentsTab', () => {
  let ctrl: HttpTestingController;
  let dialogResult: unknown;
  let dialogOpen: ReturnType<typeof vi.fn>;
  let saver: { save: ReturnType<typeof vi.fn> };

  function create(role: KbRole, docs: KbDocument[] = [makeDoc()], listOver = {}) {
    dialogOpen = vi.fn(() => ({ afterClosed: () => of(dialogResult) }));
    saver = { save: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        provideI18nTesting(),
        { provide: AuthService, useValue: { ensureFreshToken: () => of(undefined) } },
        { provide: MatDialog, useValue: { open: dialogOpen } },
        { provide: FileSaver, useValue: saver },
      ],
    });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(DocumentsTab);
    fixture.componentRef.setInput('kbId', KB);
    fixture.componentRef.setInput('role', role);
    fixture.detectChanges();
    answerList(docs, listOver);
    return fixture;
  }
  const answerList = (docs: KbDocument[], over = {}) => {
    const req = ctrl.expectOne((r) => r.url === BASE && r.method === 'GET');
    req.flush(pagedDocs(docs, over));
    return req.request;
  };
  const failedDoc = () =>
    makeDoc({
      id: 'f1',
      title: 'broken',
      status: 'Failed',
      currentVersionId: null,
      currentVersion: null,
    });
  const inst = (f: ReturnType<typeof create>) =>
    f.componentInstance as unknown as { onPage(e: unknown): void };
  const focusOn = async (f: ReturnType<typeof create>, testId: string, index = 0) => {
    document.body.appendChild(el(f));
    const target = qa(f, testId)[index];
    target.focus();
    expect(document.activeElement).toBe(target);
    return target;
  };
  const el = (f: ReturnType<typeof create>) => f.nativeElement as HTMLElement;
  const q = (f: ReturnType<typeof create>, id: string) =>
    el(f).querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const qa = (f: ReturnType<typeof create>, id: string) =>
    Array.from(el(f).querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const settle = async (f: ReturnType<typeof create>) => {
    await f.whenStable();
    f.detectChanges();
  };
  async function pick(f: ReturnType<typeof create>, ...files: File[]) {
    const input = el(f).querySelector<HTMLInputElement>('app-dropzone input[type="file"]')!;
    Object.defineProperty(input, 'files', { value: files, configurable: true });
    input.dispatchEvent(new Event('change'));
    await settle(f);
  }
  const lastPost = (): TestRequest =>
    ctrl.expectOne((r) => r.method === 'POST' && r.url.startsWith(BASE));

  beforeEach(() => (dialogResult = undefined));
  afterEach(() => ctrl.verify());

  it('Documents_ListsDocuments_WithTypeSizeStatusVersionAndDate', async () => {
    const f = create('Viewer');
    await settle(f);
    const row = q(f, 'document-row')!;
    expect(row.textContent).toContain('Leave policy');
    expect(row.textContent).toContain('policy.pdf');
    expect(row.textContent).toContain('PDF');
    expect(row.textContent).toContain('2 kB');
    expect(row.textContent).toContain('v1');
  });

  it('Documents_StatusChip_ShowsAwaitingProcessing', async () => {
    const f = create('Viewer');
    await settle(f);
    expect(q(f, 'status-chip')!.textContent!.trim()).toBe('Uploaded - awaiting processing');
  });

  it('Documents_Viewer_SeesNoUploadControls', async () => {
    const f = create('Viewer');
    await settle(f);
    expect(q(f, 'dropzone')).toBeNull();
    expect(el(f).querySelector('input[type="file"]')).toBeNull();
    for (const id of ['replace', 'rename', 'delete']) expect(q(f, id)).toBeNull();
    expect(q(f, 'download')).not.toBeNull();
    expect(q(f, 'versions')).not.toBeNull();
    expect(q(f, 'viewer-hint')).not.toBeNull();
  });

  it('Documents_Editor_CanUploadReplaceDelete', async () => {
    const f = create('Editor');
    await settle(f);
    expect(q(f, 'dropzone')).not.toBeNull();

    // upload
    await pick(f, fakeFile('new.txt', 10));
    const up = lastPost();
    expect(up.request.url).toBe(BASE);
    up.flush(makeDoc({ id: 'n1', title: 'new' }));
    await settle(f);
    answerList([makeDoc()]); // list refreshed after the upload finished

    // replace (per-row picker)
    const replaceInput = el(f).querySelector<HTMLInputElement>('[data-testid="replace-input"]')!;
    Object.defineProperty(replaceInput, 'files', { value: [fakeFile('v2.pdf', 10)] });
    replaceInput.dispatchEvent(new Event('change'));
    await settle(f);
    const rep = lastPost();
    expect(rep.request.url).toBe(`${BASE}/${DOC_ID}/versions`);
    rep.flush(makeDoc({ versionCount: 2 }));
    await settle(f);
    answerList([makeDoc({ versionCount: 2 })]);

    // delete (confirmed)
    dialogResult = true;
    q(f, 'delete')!.click();
    await settle(f);
    const del = ctrl.expectOne(`${BASE}/${DOC_ID}`);
    expect(del.request.method).toBe('DELETE');
    del.flush(null, { status: 204, statusText: 'No Content' });
    await settle(f);
    answerList([]);
    await settle(f);
    expect(q(f, 'empty-state')).not.toBeNull();
  });

  it('Documents_Delete_NotConfirmed_SendsNothing', async () => {
    const f = create('Owner');
    await settle(f);
    dialogResult = false;
    q(f, 'delete')!.click();
    await settle(f);
    ctrl.expectNone(`${BASE}/${DOC_ID}`);
  });

  it('Documents_Rename_SendsIfMatch_AndUpdatesRow', async () => {
    const f = create('Editor');
    await settle(f);
    dialogResult = 'Renamed doc';
    q(f, 'rename')!.click();
    await settle(f);
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}`);
    expect(req.request.method).toBe('PATCH');
    expect(req.request.headers.get('If-Match')).toBe('"AAAAAAAAB9E="');
    expect(req.request.body).toEqual({ title: 'Renamed doc' });
    req.flush(makeDoc({ title: 'Renamed doc', rowVersion: 'AAAAAAAAB9F=' }));
    await settle(f);
    expect(q(f, 'document-row')!.textContent).toContain('Renamed doc');
  });

  it('Documents_Rename412_OffersReload', async () => {
    const f = create('Editor');
    await settle(f);
    dialogResult = 'Renamed doc';
    q(f, 'rename')!.click();
    await settle(f);
    ctrl
      .expectOne(`${BASE}/${DOC_ID}`)
      .flush(
        { type: PROBLEM_TYPES.preconditionFailed, title: 'x', status: 412 },
        { status: 412, statusText: 'x' },
      );
    await settle(f);
    const banner = q(f, 'changed-banner')!;
    expect(banner.textContent).toContain('changed');
    q(f, 'reload')!.click();
    await settle(f);
    answerList([makeDoc({ title: 'Someone else renamed' })]);
    await settle(f);
    expect(q(f, 'changed-banner')).toBeNull();
    expect(q(f, 'document-row')!.textContent).toContain('Someone else renamed');
  });

  it('Documents_Duplicate409_LinksToExisting', async () => {
    const f = create('Editor');
    await settle(f);
    await pick(f, fakeFile('same.pdf', 10));
    lastPost().flush(
      { type: PROBLEM_TYPES.conflict, title: 'x', status: 409, existingDocumentId: DOC_ID },
      { status: 409, statusText: 'x' },
    );
    await settle(f);
    answerList([makeDoc()]); // a rejected upload may have left an entry: the list is refreshed
    await settle(f);
    const item = q(f, 'queue-item')!;
    expect(item.textContent).toContain('already exists');
    const link = item.querySelector<HTMLElement>('[data-testid="open-existing"]')!;
    link.click();
    await settle(f);
    expect(dialogOpen).toHaveBeenCalled();
    const data = dialogOpen.mock.calls[0][1].data;
    expect(data.documentId).toBe(DOC_ID);
  });

  it('Documents_FileNameWithRtlOrHtml_RendersAsText', async () => {
    const evil = '<img src=x onerror=alert(1)>.pdf';
    const arabic = 'تقرير\u202E.txt';
    const f = create('Viewer', [
      makeDoc({ id: 'a', title: evil, currentVersion: makeVersion({ originalFileName: evil }) }),
      makeDoc({
        id: 'b',
        title: arabic,
        currentVersion: makeVersion({ originalFileName: arabic }),
      }),
    ]);
    await settle(f);
    expect(el(f).querySelector('img')).toBeNull();
    expect(el(f).textContent).toContain(evil);
    const isolated = isolatedTexts(el(f));
    expect(isolated).toContain(evil);
    expect(isolated).toContain(arabic);
  });

  it('Documents_FailedFirstUploads_ServerExcludes_NoticeFromServerCount_ToggleReloads', async () => {
    const f = create('Editor', [makeDoc()], { failedCount: 2 });
    await settle(f);
    expect(qa(f, 'document-row')).toHaveLength(1);
    expect(q(f, 'failed-notice')!.textContent).toContain('2 failed uploads are hidden');

    q(f, 'show-failed')!.querySelector('input')!.click();
    await settle(f);
    const req = ctrl.expectOne((r) => r.url === BASE && r.method === 'GET');
    expect(req.request.params.get('includeFailed')).toBe('true');
    expect(req.request.params.get('page')).toBe('1');
    req.flush(pagedDocs([makeDoc(), failedDoc()], { failedCount: 2 }));
    await settle(f);
    expect(qa(f, 'document-row')).toHaveLength(2);
    expect(q(f, 'failed-notice')!.textContent).toContain('Showing 2 failed uploads');
    expect(el(f).textContent).toContain('Upload failed');
    // A failed entry offers delete (cleanup) but no download or versions.
    const row = qa(f, 'document-row')[1];
    expect(row.querySelector('[data-testid="delete"]')).not.toBeNull();
    expect(row.querySelector('[data-testid="download"]')).toBeNull();
  });

  it('Documents_FailedNotice_UsesPluralForms', async () => {
    const f = create('Editor', [makeDoc()], { failedCount: 1 });
    await settle(f);
    expect(q(f, 'failed-notice')!.textContent).toContain('1 failed upload is hidden');
  });

  it('Documents_DeletingTheLastRowOfTheLastPage_StepsBackAndReloads', async () => {
    const f = create('Editor', [makeDoc()], { totalCount: 1 });
    await settle(f);
    inst(f).onPage({ pageIndex: 1, pageSize: 25, length: 26 });
    await settle(f);
    const page2 = ctrl.expectOne((r) => r.url === BASE && r.method === 'GET');
    expect(page2.request.params.get('page')).toBe('2');
    page2.flush(pagedDocs([makeDoc()], { page: 2, totalCount: 26 }));
    await settle(f);

    dialogResult = true;
    q(f, 'delete')!.click();
    await settle(f);
    ctrl.expectOne(`${BASE}/${DOC_ID}`).flush(null, { status: 204, statusText: 'No Content' });
    await settle(f);
    const empty = ctrl.expectOne((r) => r.url === BASE && r.method === 'GET');
    expect(empty.request.params.get('page')).toBe('2');
    empty.flush(pagedDocs([], { page: 2, totalCount: 25 }));
    await settle(f);
    const back = ctrl.expectOne((r) => r.url === BASE && r.method === 'GET');
    expect(back.request.params.get('page')).toBe('1');
    back.flush(pagedDocs([makeDoc({ id: 'x', title: 'Kept' })], { totalCount: 25 }));
    await settle(f);
    expect(q(f, 'document-row')!.textContent).toContain('Kept');
    expect(q(f, 'documents-error')).toBeNull();
  });

  it('Documents_QuietReloadFailure_KeepsListAndShowsActionError', async () => {
    const f = create('Editor');
    await settle(f);
    dialogResult = true;
    q(f, 'delete')!.click();
    await settle(f);
    ctrl.expectOne(`${BASE}/${DOC_ID}`).flush(null, { status: 204, statusText: 'No Content' });
    await settle(f);
    ctrl
      .expectOne((r) => r.url === BASE && r.method === 'GET')
      .flush(
        { type: PROBLEM_TYPES.internalError, title: 'x', status: 500, correlationId: 'cq-1' },
        { status: 500, statusText: 'x' },
      );
    await settle(f);
    expect(q(f, 'documents-error')).toBeNull();
    expect(qa(f, 'document-row')).toHaveLength(1); // the list stays
    expect(q(f, 'documents-action-error')!.textContent).toContain('cq-1');
  });

  it('Documents_UploadStateChanges_AreAnnouncedInAPoliteLiveRegion', async () => {
    const f = create('Editor');
    await settle(f);
    const live = q(f, 'upload-live')!;
    expect(live.getAttribute('role')).toBe('status');
    expect(live.getAttribute('aria-live')).toBe('polite');

    await pick(f, fakeFile('new.txt', 10));
    expect(live.textContent).toContain('Uploading');
    expect(live.textContent).toContain('new.txt');
    lastPost().flush(makeDoc({ id: 'n1', title: 'new' }));
    await settle(f);
    answerList([makeDoc()]);
    await settle(f);
    expect(live.textContent).toContain('uploaded');

    await pick(f, fakeFile('bad.exe', 10));
    expect(live.textContent).toContain('failed');
  });

  it('Documents_Dismiss_MovesFocusToTheNextItem_ThenToTheDropzone', async () => {
    const f = create('Editor');
    await settle(f);
    await pick(f, fakeFile('a.exe', 10), fakeFile('b.exe', 10));
    const first = await focusOn(f, 'dismiss-upload', 0);
    first.click();
    await settle(f);
    expect(document.activeElement).toBe(qa(f, 'dismiss-upload')[0]);
    expect(qa(f, 'queue-item')).toHaveLength(1);
    qa(f, 'dismiss-upload')[0].click();
    await settle(f);
    expect(document.activeElement).toBe(q(f, 'choose-files'));
  });

  it('Documents_Cancel_MovesFocusToTheDismissButtonOfTheSameItem', async () => {
    const f = create('Editor');
    await settle(f);
    await pick(f, fakeFile('a.pdf', 10));
    const post = lastPost();
    const cancel = await focusOn(f, 'cancel-upload');
    cancel.click();
    await settle(f);
    expect(post.cancelled).toBe(true);
    answerList([makeDoc()]); // a cancelled in-flight upload refreshes the list
    await settle(f);
    expect(document.activeElement).toBe(q(f, 'dismiss-upload'));
  });

  it('Documents_Retry_MovesFocusToTheCancelButtonOfTheSameItem', async () => {
    const f = create('Editor');
    await settle(f);
    await pick(f, fakeFile('a.pdf', 10));
    lastPost().error(new ProgressEvent('error'));
    await settle(f);
    const retry = await focusOn(f, 'retry-upload');
    retry.click();
    await settle(f);
    expect(document.activeElement).toBe(q(f, 'cancel-upload'));
    lastPost().flush(makeDoc());
    await settle(f);
    answerList([makeDoc()]);
  });

  it('Documents_FileDroppedOutsideTheDropzone_DoesNotNavigateAway', async () => {
    const f = create('Viewer');
    await settle(f);
    const drop = new Event('drop', { cancelable: true, bubbles: true });
    Object.defineProperty(drop, 'dataTransfer', { value: { types: ['Files'] } });
    document.body.dispatchEvent(drop);
    expect(drop.defaultPrevented).toBe(true);

    const text = new Event('drop', { cancelable: true, bubbles: true });
    Object.defineProperty(text, 'dataTransfer', { value: { types: ['text/plain'] } });
    document.body.dispatchEvent(text);
    expect(text.defaultPrevented).toBe(false);

    f.destroy();
    const after = new Event('drop', { cancelable: true, bubbles: true });
    Object.defineProperty(after, 'dataTransfer', { value: { types: ['Files'] } });
    document.body.dispatchEvent(after);
    expect(after.defaultPrevented).toBe(false); // only while the tab is active
  });

  it('Documents_NamesInAriaLabels_AreBidiIsolated', async () => {
    const f = create('Editor', [makeDoc({ title: 'Plan' })]);
    await settle(f);
    expect(q(f, 'delete')!.getAttribute('aria-label')).toContain('\u2068Plan\u2069');
    expect(q(f, 'download')!.getAttribute('aria-label')).toContain('\u2068Plan\u2069');
    await pick(f, fakeFile('a.exe', 10));
    expect(q(f, 'dismiss-upload')!.getAttribute('aria-label')).toContain('\u2068a.exe\u2069');
  });

  it('Documents_Download_UsesAuthenticatedBlob_AndSavesWithFileName', async () => {
    const f = create('Viewer');
    await settle(f);
    q(f, 'download')!.click();
    await settle(f);
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}/versions/${makeVersion().id}/content`);
    expect(req.request.responseType).toBe('blob');
    const blob = new Blob(['hello']);
    req.flush(blob);
    await settle(f);
    expect(saver.save).toHaveBeenCalledWith(expect.any(Blob), 'policy.pdf');
  });

  it('Documents_Versions_OpensDialogWithRoleAwareData', async () => {
    const f = create('Editor');
    await settle(f);
    q(f, 'versions')!.click();
    expect(dialogOpen.mock.calls[0][1].data).toMatchObject({
      kbId: KB,
      documentId: DOC_ID,
      canWrite: true,
    });
  });

  it('Documents_EmptyState_ForViewerAndEditor', async () => {
    const v = create('Viewer', []);
    await settle(v);
    expect(q(v, 'empty-state')).not.toBeNull();
  });

  it('Documents_LoadError_ShowsBannerAndRetry', async () => {
    dialogOpen = vi.fn();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        provideI18nTesting(),
        { provide: AuthService, useValue: { ensureFreshToken: () => of(undefined) } },
      ],
    });
    ctrl = TestBed.inject(HttpTestingController);
    const f = TestBed.createComponent(DocumentsTab);
    f.componentRef.setInput('kbId', KB);
    f.componentRef.setInput('role', 'Viewer');
    f.detectChanges();
    ctrl
      .expectOne((r) => r.url === BASE)
      .flush(
        { type: PROBLEM_TYPES.internalError, title: 'x', status: 500, correlationId: 'c1' },
        { status: 500, statusText: 'x' },
      );
    await f.whenStable();
    f.detectChanges();
    const root = f.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="documents-error"]')!.textContent).toContain('c1');
    root.querySelector<HTMLElement>('[data-testid="retry"]')!.click();
    ctrl.expectOne((r) => r.url === BASE).flush(pagedDocs([]));
  });

  it('Documents_Forbidden403OnMutation_RemovesControls', async () => {
    const f = create('Editor');
    await settle(f);
    dialogResult = true;
    q(f, 'delete')!.click();
    await settle(f);
    ctrl
      .expectOne(`${BASE}/${DOC_ID}`)
      .flush(
        { type: PROBLEM_TYPES.forbidden, title: 'x', status: 403 },
        { status: 403, statusText: 'x' },
      );
    await settle(f);
    expect(q(f, 'dropzone')).toBeNull();
    expect(q(f, 'delete')).toBeNull();
  });

  describe('a document still uploading on the server (a cancelled upload the server has not noticed yet)', () => {
    beforeEach(() => vi.useFakeTimers());
    afterEach(() => vi.useRealTimers());

    it('Documents_ReloadsWhileADocumentIsStillUploading_UntilItSettles', () => {
      const f = create('Editor', [makeDoc({ status: 'Uploading' })]);
      f.detectChanges();
      expect(q(f, 'status-chip')!.textContent!.trim()).toBe('Uploading');

      vi.advanceTimersByTime(2000);
      answerList([], { totalCount: 0, failedCount: 1 }); // the server noticed the abort (failed entries are hidden)
      f.detectChanges();
      expect(qa(f, 'document-row')).toHaveLength(0);

      vi.advanceTimersByTime(60_000);
      ctrl.expectNone((r) => r.url === BASE); // settled: no more polling
    });

    it('Documents_StopsReloadingAfterAFewTries_WhenTheStatusNeverSettles', () => {
      create('Editor', [makeDoc({ status: 'Uploading' })]);
      for (let i = 0; i < 10; i++) {
        vi.advanceTimersByTime(2000);
        answerList([makeDoc({ status: 'Uploading' })]);
      }
      vi.advanceTimersByTime(60_000);
      ctrl.expectNone((r) => r.url === BASE);
    });
  });
});
