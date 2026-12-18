import { provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  HttpTestingController,
  TestRequest,
  provideHttpClientTesting,
} from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { PROBLEM_TYPES } from '../../core/api/problem-details';
import { authInterceptor } from '../../core/auth/auth.interceptor';
import { AuthService } from '../../core/auth/auth.service';
import { MAX_FILE_BYTES, UploadQueue } from './upload-queue.service';
import { fakeFile, makeDoc } from './documents.testing';

const KB = '11111111-1111-4111-8111-111111111111';
const BASE = `/api/knowledge-bases/${KB}/documents`;

describe('UploadQueue', () => {
  let queue: UploadQueue;
  let ctrl: HttpTestingController;
  let ensure: ReturnType<typeof vi.fn>;
  let fresh$: Subject<void> | null;

  beforeEach(() => {
    fresh$ = null;
    ensure = vi.fn(() => {
      fresh$ = new Subject<void>();
      return fresh$;
    });
    TestBed.configureTestingModule({
      providers: [
        UploadQueue,
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: { ensureFreshToken: ensure } },
      ],
    });
    queue = TestBed.inject(UploadQueue);
    ctrl = TestBed.inject(HttpTestingController);
  });
  afterEach(() => {
    queue.cancelAll();
    ctrl.verify();
  });

  /** The token-freshness check passes, then the request is observable. */
  const start = (): TestRequest => {
    fresh$!.next();
    fresh$!.complete();
    return ctrl.expectOne(BASE);
  };
  const problem = (status: number, type: string, extra: object = {}) => ({
    type,
    title: 'T',
    status,
    ...extra,
  });
  const fail = (req: TestRequest, status: number, type: string, extra: object = {}) =>
    req.flush(problem(status, type, extra), { status, statusText: 'x' });
  const statuses = () => queue.items().map((i) => i.status);

  it('UploadQueue_RunsSequentially_AndCancelAborts', () => {
    queue.add(KB, [fakeFile('a.txt'), fakeFile('b.txt')]);
    expect(statuses()).toEqual(['uploading', 'queued']);
    expect(ensure).toHaveBeenCalledTimes(1);
    const first = start();
    ctrl.expectNone(BASE); // the second waits for the first

    queue.cancel(queue.items()[0].id);
    expect(first.cancelled).toBe(true);
    expect(statuses()).toEqual(['cancelled', 'uploading']);

    const second = start();
    second.flush(makeDoc());
    expect(statuses()).toEqual(['cancelled', 'done']);
  });

  it('UploadQueue_CancelQueuedItem_NeverSendsIt', () => {
    queue.add(KB, [fakeFile('a.txt'), fakeFile('b.txt')]);
    queue.cancel(queue.items()[1].id);
    start().flush(makeDoc());
    ctrl.expectNone(BASE);
    expect(statuses()).toEqual(['done', 'cancelled']);
  });

  it('UploadQueue_Progress_IsReportedAsPercent', () => {
    queue.add(KB, [fakeFile('a.txt')]);
    const req = start();
    req.event({ type: 1, loaded: 30, total: 120 });
    expect(queue.items()[0].progress).toBe(25);
    req.flush(makeDoc());
    expect(queue.items()[0].progress).toBe(100);
  });

  it('UploadQueue_ClientPrecheck_RejectsWrongTypeSizeAndEmpty', () => {
    queue.add(KB, [
      fakeFile('run.exe', 10),
      fakeFile('big.pdf', MAX_FILE_BYTES + 1),
      fakeFile('empty.txt', 0),
      fakeFile('noext', 10),
      fakeFile('ok.TXT', MAX_FILE_BYTES),
    ]);
    const items = queue.items();
    expect(items.slice(0, 4).map((i) => i.status)).toEqual(['error', 'error', 'error', 'error']);
    expect(items.slice(0, 4).map((i) => i.errorKey)).toEqual([
      'documents.precheck.type',
      'documents.precheck.tooLarge',
      'documents.precheck.empty',
      'documents.precheck.type',
    ]);
    expect(items.slice(0, 4).every((i) => !i.retryable)).toBe(true);
    // Only the acceptable file is sent: the server stays the authority for everything else.
    expect(items[4].status).toBe('uploading');
    start().flush(makeDoc());
  });

  it.each([
    [422, PROBLEM_TYPES.fileRejected, 'empty', 'documents.error.rejected.empty'],
    [422, PROBLEM_TYPES.fileRejected, 'corrupt', 'documents.error.rejected.corrupt'],
    [422, PROBLEM_TYPES.fileRejected, 'malware', 'documents.error.rejected.malware'],
    [422, PROBLEM_TYPES.fileRejected, 'something_new', 'documents.error.rejected.generic'],
    [413, PROBLEM_TYPES.payloadTooLarge, 'too_large', 'documents.error.tooLarge'],
    [
      415,
      PROBLEM_TYPES.unsupportedMediaType,
      'unsupported_type',
      'documents.error.unsupportedType',
    ],
    [
      415,
      PROBLEM_TYPES.unsupportedMediaType,
      'content_mismatch',
      'documents.error.contentMismatch',
    ],
    [415, PROBLEM_TYPES.unsupportedMediaType, undefined, 'documents.error.unsupportedType'],
  ])(
    'UploadQueue_ServerRejectionCodes_MapToTranslatedMessages(%i %s %s)',
    (status, type, code, key) => {
      queue.add(KB, [fakeFile('a.pdf')]);
      fail(start(), status, type, code ? { code } : {});
      const item = queue.items()[0];
      expect(item.status).toBe('error');
      expect(item.errorKey).toBe(key);
      expect(item.retryable).toBe(false); // the same file would be rejected again
    },
  );

  it('UploadQueue_Duplicate409_KeepsExistingDocumentId', () => {
    queue.add(KB, [fakeFile('a.pdf')]);
    fail(start(), 409, PROBLEM_TYPES.conflict, { existingDocumentId: 'doc-7', code: 'duplicate' });
    const item = queue.items()[0];
    expect(item.errorKey).toBe('documents.error.duplicate');
    expect(item.existingDocumentId).toBe('doc-7');
  });

  it('UploadQueue_NetworkAndServerErrors_AreRetryable_AndRetryResends', () => {
    queue.add(KB, [fakeFile('a.pdf')]);
    start().error(new ProgressEvent('error'));
    let item = queue.items()[0];
    expect(item.status).toBe('error');
    expect(item.errorKey).toBe('errors.network');
    expect(item.retryable).toBe(true);

    queue.retry(item.id);
    expect(queue.items()[0].status).toBe('uploading');
    start().flush(makeDoc());
    item = queue.items()[0];
    expect(item.status).toBe('done');
    expect(ensure).toHaveBeenCalledTimes(2);
  });

  it('UploadQueue_ServerFault_ShowsCorrelationId', () => {
    queue.add(KB, [fakeFile('a.pdf')]);
    fail(start(), 500, PROBLEM_TYPES.internalError, { correlationId: 'cid-5' });
    expect(queue.items()[0].correlationId).toBe('cid-5');
  });

  it('UploadQueue_Replace_PostsToVersionsRoute', () => {
    queue.add(KB, [fakeFile('v2.pdf')], 'doc-1');
    fresh$!.next();
    ctrl.expectOne(`${BASE}/doc-1/versions`).flush(makeDoc());
    expect(statuses()).toEqual(['done']);
  });

  it('Upload_RefreshesTokenBeforeStart_WhenNearExpiry', () => {
    queue.add(KB, [fakeFile('a.pdf')]);
    expect(ensure).toHaveBeenCalledWith(expect.any(Number));
    expect(ensure.mock.calls[0][0]).toBeGreaterThanOrEqual(60_000);
    ctrl.expectNone(BASE); // nothing is sent while the refresh is pending
    const req = start();
    // A token that is valid for the whole upload means the interceptor never has to retry (no duplicate upload).
    req.flush(makeDoc());
  });

  it('Upload_RefreshFailure_MarksItemFailed_WithoutSending', () => {
    queue.add(KB, [fakeFile('a.pdf')]);
    fresh$!.error(Object.assign(new Error('x'), { type: PROBLEM_TYPES.unauthorized, status: 401 }));
    expect(queue.items()[0].status).toBe('error');
    ctrl.expectNone(BASE);
  });

  it('UploadQueue_Changes_BumpsWhenAnItemSettles', () => {
    const before = queue.changes();
    queue.add(KB, [fakeFile('a.pdf')]);
    start().flush(makeDoc());
    expect(queue.changes()).toBeGreaterThan(before);
  });

  it('UploadQueue_ReleasesFileOnceSettled_KeepsItForRetryableErrors', () => {
    queue.add(KB, [fakeFile('ok.pdf', 11), fakeFile('rej.pdf', 12), fakeFile('net.pdf', 13), fakeFile('c.pdf', 14)]);
    start().flush(makeDoc());
    fail(start(), 422, PROBLEM_TYPES.fileRejected, { code: 'corrupt' });
    start().error(new ProgressEvent('error'));
    queue.cancel(queue.items()[3].id);
    const [done, rejected, network, cancelled] = queue.items();
    expect(done.file).toBeUndefined();
    expect(rejected.file).toBeUndefined();
    expect(cancelled.file).toBeUndefined();
    expect(network.file).toBeDefined(); // a retry needs it
    expect([done.name, done.size]).toEqual(['ok.pdf', 11]);
    expect([rejected.name, rejected.size]).toEqual(['rej.pdf', 12]);
    expect([cancelled.name, cancelled.size]).toEqual(['c.pdf', 14]);

    queue.retry(network.id);
    start().flush(makeDoc());
    expect(queue.items()[2].file).toBeUndefined();
    expect(queue.items()[2].status).toBe('done');
  });

  it('UploadQueue_Dismiss_RemovesFinishedItems', () => {
    queue.add(KB, [fakeFile('a.exe')]);
    queue.dismiss(queue.items()[0].id);
    expect(queue.items()).toEqual([]);
  });
});
