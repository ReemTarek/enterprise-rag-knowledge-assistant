import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MAT_DIALOG_DATA, MatDialogRef } from '@angular/material/dialog';
import { PROBLEM_TYPES } from '../../../core/api/problem-details';
import { authInterceptor } from '../../../core/auth/auth.interceptor';
import { provideI18nTesting } from '../../../core/i18n/i18n.testing';
import { FileSaver } from '../file-saver';
import { DOC_ID, fakeFile, makeDoc, makeVersion } from '../documents.testing';
import { VersionHistoryDialog, VersionHistoryDialogData } from './version-history-dialog';

const KB = '11111111-1111-4111-8111-111111111111';
const URL_ = `/api/knowledge-bases/${KB}/documents/${DOC_ID}`;

describe('VersionHistoryDialog', () => {
  let ctrl: HttpTestingController;
  const close = vi.fn();
  const save = vi.fn();

  function create(canWrite: boolean) {
    close.mockReset();
    save.mockReset();
    const data: VersionHistoryDialogData = {
      kbId: KB,
      documentId: DOC_ID,
      title: 'Leave policy',
      canWrite,
    };
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        provideI18nTesting(),
        { provide: MAT_DIALOG_DATA, useValue: data },
        { provide: MatDialogRef, useValue: { close } },
        { provide: FileSaver, useValue: { save } },
      ],
    });
    ctrl = TestBed.inject(HttpTestingController);
    const f = TestBed.createComponent(VersionHistoryDialog);
    f.detectChanges();
    return f;
  }
  const versions = [
    makeVersion({ id: 'v2', versionNumber: 2, originalFileName: 'policy-v2.pdf', sizeBytes: 3072 }),
    makeVersion({ id: 'v1', versionNumber: 1 }),
    makeVersion({
      id: 'vf',
      versionNumber: 3,
      status: 'Failed',
      errorCode: 'corrupt',
      sizeBytes: null,
    }),
  ];
  const load = async (f: ReturnType<typeof create>) => {
    ctrl
      .expectOne(URL_)
      .flush(makeDoc({ versions, versionCount: 2, currentVersionId: 'v2' }), {
        headers: { ETag: '"x"' },
      });
    await f.whenStable();
    f.detectChanges();
  };
  afterEach(() => ctrl.verify());

  it('VersionHistory_ListsVersions_NewestFirst_WithDownloadForFinishedOnes', async () => {
    const f = create(false);
    await load(f);
    const el = f.nativeElement as HTMLElement;
    const rows = el.querySelectorAll('[data-testid="version-row"]');
    expect(rows).toHaveLength(3);
    expect(rows[0].textContent).toContain('policy-v2.pdf');
    expect(rows[0].textContent).toContain('Current');
    expect(rows[0].querySelector('[data-testid="download-version"]')).not.toBeNull();
    // The failed version has nothing to download.
    expect(rows[2].querySelector('[data-testid="download-version"]')).toBeNull();
    expect(el.querySelector('[data-testid="replace-version"]')).toBeNull(); // viewer
  });

  it('VersionHistory_Download_FetchesBlobAndSaves', async () => {
    const f = create(false);
    await load(f);
    (f.nativeElement as HTMLElement)
      .querySelector<HTMLElement>('[data-testid="download-version"]')!
      .click();
    const req = ctrl.expectOne(`${URL_}/versions/v2/content`);
    expect(req.request.responseType).toBe('blob');
    req.flush(new Blob(['x']));
    await f.whenStable();
    expect(save).toHaveBeenCalledWith(expect.any(Blob), 'policy-v2.pdf');
  });

  it('VersionHistory_Editor_CanPickReplacementFile_ClosesWithIt', async () => {
    const f = create(true);
    await load(f);
    const input = (f.nativeElement as HTMLElement).querySelector<HTMLInputElement>(
      'input[type="file"]',
    )!;
    const file = fakeFile('new.pdf', 10);
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    expect(close).toHaveBeenCalledWith({ replaceFile: file });
  });

  it('VersionHistory_NotFound_ShowsNotFoundMessage', async () => {
    const f = create(false);
    ctrl
      .expectOne(URL_)
      .flush(
        { type: PROBLEM_TYPES.notFound, title: 'x', status: 404 },
        { status: 404, statusText: 'x' },
      );
    await f.whenStable();
    f.detectChanges();
    expect(
      (f.nativeElement as HTMLElement).querySelector('[data-testid="versions-not-found"]'),
    ).not.toBeNull();
  });
});
