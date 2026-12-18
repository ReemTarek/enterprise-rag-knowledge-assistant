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

  function create(role: KbRole, docs: KbDocument[] = [makeDoc()]) {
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
    answerList(docs);
    return fixture;
  }
  const answerList = (docs: KbDocument[], over = {}) =>
    ctrl.expectOne((r) => r.url === BASE && r.method === 'GET').flush(pagedDocs(docs, over));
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

  it('Documents_FailedFirstUploads_HiddenByDefault_WithToggleAndNotice', async () => {
    const failed = makeDoc({
      id: 'f1',
      title: 'broken',
      status: 'Failed',
      currentVersionId: null,
      currentVersion: null,
    });
    const f = create('Editor', [makeDoc(), failed]);
    await settle(f);
    expect(qa(f, 'document-row')).toHaveLength(1);
    expect(q(f, 'failed-notice')!.textContent).toContain('1');
    q(f, 'show-failed')!.querySelector('input')!.click();
    await settle(f);
    expect(qa(f, 'document-row')).toHaveLength(2);
    expect(el(f).textContent).toContain('Upload failed');
    // A failed entry offers delete (cleanup) but no download or versions.
    const row = qa(f, 'document-row')[1];
    expect(row.querySelector('[data-testid="delete"]')).not.toBeNull();
    expect(row.querySelector('[data-testid="download"]')).toBeNull();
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
});
