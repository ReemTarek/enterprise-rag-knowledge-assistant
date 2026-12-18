import { HttpEventType, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { DocumentsApi } from './documents.api';
import { UploadEvent } from './documents.models';
import { DOC_ID, VERSION_ID, fakeFile, makeDoc, pagedDocs } from './documents.testing';

const KB = '11111111-1111-4111-8111-111111111111';
const BASE = `/api/knowledge-bases/${KB}/documents`;

describe('DocumentsApi', () => {
  let api: DocumentsApi;
  let ctrl: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(DocumentsApi);
    ctrl = TestBed.inject(HttpTestingController);
  });
  afterEach(() => ctrl.verify());

  it('DocumentsApi_List_SendsPagingAndOptionalStatus', () => {
    let total = -1;
    api.list(KB, 2, 10, 'Failed').subscribe((p) => (total = p.totalCount));
    const req = ctrl.expectOne((r) => r.url === BASE);
    expect(req.request.params.get('page')).toBe('2');
    expect(req.request.params.get('pageSize')).toBe('10');
    expect(req.request.params.get('status')).toBe('Failed');
    req.flush(pagedDocs([makeDoc()], { totalCount: 1 }));
    expect(total).toBe(1);
  });

  it('DocumentsApi_List_SendsIncludeFailedOnlyWhenTrue_AndReturnsFailedCount', () => {
    let failed = -1;
    api.list(KB, 1, 25, undefined, true).subscribe((p) => (failed = p.failedCount));
    const on = ctrl.expectOne((r) => r.url === BASE);
    expect(on.request.params.get('includeFailed')).toBe('true');
    on.flush(pagedDocs([], { failedCount: 3 }));
    expect(failed).toBe(3);

    api.list(KB, 1, 25).subscribe();
    const off = ctrl.expectOne((r) => r.url === BASE);
    expect(off.request.params.has('includeFailed')).toBe(false);
    off.flush(pagedDocs([]));
  });

  it('DocumentsApi_List_OmitsStatusWhenNotGiven', () => {
    api.list(KB, 1, 25).subscribe();
    const req = ctrl.expectOne((r) => r.url === BASE);
    expect(req.request.params.has('status')).toBe(false);
    req.flush(pagedDocs([]));
  });

  it('DocumentsApi_Upload_SendsMultipart_TitleBeforeFile_FieldNamedFile', () => {
    api.upload(KB, fakeFile('a.txt'), 'My title').subscribe();
    const req = ctrl.expectOne(BASE);
    expect(req.request.method).toBe('POST');
    const body = req.request.body as FormData;
    expect(body).toBeInstanceOf(FormData);
    expect([...body.keys()]).toEqual(['title', 'file']);
    expect((body.get('file') as File).name).toBe('a.txt');
    expect(req.request.reportProgress).toBe(true);
    // The browser sets the multipart boundary; a manual Content-Type would break it.
    expect(req.request.headers.has('Content-Type')).toBe(false);
    req.flush(makeDoc());
  });

  it('DocumentsApi_Upload_OmitsTitleWhenAbsent', () => {
    api.upload(KB, fakeFile('a.txt')).subscribe();
    const req = ctrl.expectOne(BASE);
    expect([...(req.request.body as FormData).keys()]).toEqual(['file']);
    req.flush(makeDoc());
  });

  it('DocumentsApi_Upload_EmitsProgressThenDoneWithEtag', () => {
    const events: UploadEvent[] = [];
    api.upload(KB, fakeFile('a.txt')).subscribe((e) => events.push(e));
    const req = ctrl.expectOne(BASE);
    req.event({ type: HttpEventType.UploadProgress, loaded: 50, total: 200 });
    req.event({ type: HttpEventType.UploadProgress, loaded: 200, total: 200 });
    req.flush(makeDoc(), { headers: { ETag: '"v9"' } });
    expect(events.map((e) => e.kind)).toEqual(['progress', 'progress', 'done']);
    expect(events[0]).toEqual({ kind: 'progress', percent: 25 });
    expect(events[1]).toEqual({ kind: 'progress', percent: 100 });
    const done = events[2];
    expect(done.kind === 'done' && done.etag).toBe('"v9"');
    expect(done.kind === 'done' && done.document.id).toBe(DOC_ID);
  });

  it('DocumentsApi_Replace_PostsToVersionsRoute', () => {
    api.replace(KB, DOC_ID, fakeFile('b.pdf')).subscribe();
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}/versions`);
    expect(req.request.method).toBe('POST');
    expect([...(req.request.body as FormData).keys()]).toEqual(['file']);
    req.flush(makeDoc({ versionCount: 2 }));
  });

  it('DocumentsApi_Rename_SendsIfMatchVerbatim_AndReturnsNewEtag', () => {
    let etag = '';
    api.rename(KB, DOC_ID, 'New', '"v1"').subscribe((r) => (etag = r.etag));
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}`);
    expect(req.request.method).toBe('PATCH');
    expect(req.request.headers.get('If-Match')).toBe('"v1"');
    expect(req.request.body).toEqual({ title: 'New' });
    req.flush(makeDoc({ title: 'New' }), { headers: { ETag: '"v2"' } });
    expect(etag).toBe('"v2"');
  });

  it('DocumentsApi_Delete_Sends204Delete', () => {
    api.delete(KB, DOC_ID).subscribe();
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}`);
    expect(req.request.method).toBe('DELETE');
    req.flush(null, { status: 204, statusText: 'No Content' });
  });

  it('DocumentsApi_Download_RequestsBlob_NoTokenInUrl', () => {
    let blob: Blob | null = null;
    api.download(KB, DOC_ID, VERSION_ID).subscribe((b) => (blob = b));
    const req = ctrl.expectOne(`${BASE}/${DOC_ID}/versions/${VERSION_ID}/content`);
    expect(req.request.method).toBe('GET');
    expect(req.request.responseType).toBe('blob');
    expect(req.request.urlWithParams).not.toMatch(/token|access|\?/i);
    req.flush(new Blob(['hello']));
    expect((blob as Blob | null)?.size).toBe(5);
  });
});
