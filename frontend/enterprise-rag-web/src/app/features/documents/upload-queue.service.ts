import { Injectable, OnDestroy, inject, signal } from '@angular/core';
import { Subscription, finalize, switchMap } from 'rxjs';
import { ApiError } from '../../core/api/api-error';
import { asApiError, correlationIdFor, messageKeyFor } from '../../core/api/error-message';
import { PROBLEM_TYPES } from '../../core/api/problem-details';
import { AuthService } from '../../core/auth/auth.service';
import { DocumentsApi } from './documents.api';
import { ALLOWED_EXTENSIONS, KbDocument, MAX_FILE_BYTES } from './documents.models';

export { MAX_FILE_BYTES };

/** The access token must stay valid this long (a slow 25 MB upload) so the interceptor never retries a body. */
export const MIN_TOKEN_VALIDITY_MS = 2 * 60_000;

export type QueueStatus = 'queued' | 'uploading' | 'done' | 'error' | 'cancelled';

export interface QueueItem {
  id: number;
  kbId: string;
  /** Display data survives the File: the File itself is released once the item settles. */
  name: string;
  size: number;
  /** Only held while the item can still be sent (queued, uploading) or retried. */
  file?: File;
  /** Set for a new version of an existing document. */
  replaceDocumentId?: string;
  status: QueueStatus;
  /** 0-100. */
  progress: number;
  errorKey?: string;
  correlationId?: string;
  /** Duplicate content: the document that already has it. */
  existingDocumentId?: string;
  /** Whether trying again can succeed (network, rate limit, server fault) or would be rejected the same way. */
  retryable: boolean;
  document?: KbDocument;
}

/** Message key for a client-side precheck failure; undefined when the file passes. */
function precheck(file: File): string | undefined {
  const dot = file.name.lastIndexOf('.');
  const ext = dot >= 0 ? file.name.slice(dot + 1).toLowerCase() : '';
  if (!(ALLOWED_EXTENSIONS as readonly string[]).includes(ext)) return 'documents.precheck.type';
  if (file.size === 0) return 'documents.precheck.empty';
  if (file.size > MAX_FILE_BYTES) return 'documents.precheck.tooLarge';
  return undefined;
}

const REJECTION_CODES = new Set(['empty', 'corrupt', 'malware']);

/** Translation key (and whether a retry makes sense) for a failed upload, chosen from the problem type and code. */
export function uploadErrorFor(error: ApiError): { key: string; retryable: boolean } {
  switch (error.type) {
    case PROBLEM_TYPES.fileRejected: {
      const known = error.code !== undefined && REJECTION_CODES.has(error.code);
      return {
        key: `documents.error.rejected.${known ? error.code : 'generic'}`,
        retryable: false,
      };
    }
    case PROBLEM_TYPES.payloadTooLarge:
      return { key: 'documents.error.tooLarge', retryable: false };
    case PROBLEM_TYPES.unsupportedMediaType:
      return {
        key:
          error.code === 'content_mismatch'
            ? 'documents.error.contentMismatch'
            : 'documents.error.unsupportedType',
        retryable: false,
      };
    case PROBLEM_TYPES.conflict:
      return error.existingDocumentId !== undefined
        ? { key: 'documents.error.duplicate', retryable: false }
        : { key: messageKeyFor(error), retryable: true };
    case PROBLEM_TYPES.forbidden:
    case PROBLEM_TYPES.notFound:
      return { key: messageKeyFor(error), retryable: false };
    default:
      return { key: messageKeyFor(error), retryable: true };
  }
}

/**
 * Client-side upload queue: files go one at a time (concurrency 1) so a large batch neither floods the server's
 * per-user rate limit nor competes for bandwidth. Cancelling unsubscribes, which aborts the XHR. Provided per
 * Documents tab (not root): leaving the tab cancels what is still running.
 *
 * The extension, size and empty checks here are a convenience that saves a round trip; the server re-validates
 * everything (type by content, size on the bytes read) and is the only authority.
 */
@Injectable()
export class UploadQueue implements OnDestroy {
  private readonly api = inject(DocumentsApi);
  private readonly auth = inject(AuthService);

  readonly items = signal<QueueItem[]>([]);
  /** Bumped whenever an upload settles with a server-side effect (done, failed after reaching the server, cancelled). */
  readonly changes = signal(0);

  private nextId = 1;
  private readonly running = new Map<number, Subscription>();

  add(kbId: string, files: readonly File[], replaceDocumentId?: string): void {
    const added: QueueItem[] = files.map((file) => {
      const problem = precheck(file);
      return {
        id: this.nextId++,
        kbId,
        name: file.name,
        size: file.size,
        file: problem ? undefined : file,
        replaceDocumentId,
        status: problem ? 'error' : 'queued',
        progress: 0,
        errorKey: problem,
        retryable: false,
      };
    });
    this.items.update((list) => [...list, ...added]);
    this.pump();
  }

  cancel(id: number): void {
    const item = this.find(id);
    if (!item || (item.status !== 'queued' && item.status !== 'uploading')) return;
    const wasUploading = item.status === 'uploading';
    this.patch(id, { status: 'cancelled', file: undefined });
    this.running.get(id)?.unsubscribe();
    this.running.delete(id);
    if (wasUploading) this.bump(); // the server may already have created the entry
    this.pump();
  }

  cancelAll(): void {
    for (const item of this.items()) this.cancel(item.id);
  }

  retry(id: number): void {
    const item = this.find(id);
    if (!item || !item.retryable) return;
    this.patch(id, {
      status: 'queued',
      progress: 0,
      errorKey: undefined,
      correlationId: undefined,
      existingDocumentId: undefined,
      retryable: false,
    });
    this.pump();
  }

  dismiss(id: number): void {
    const item = this.find(id);
    if (!item || item.status === 'queued' || item.status === 'uploading') return;
    this.items.update((list) => list.filter((i) => i.id !== id));
  }

  clearFinished(): void {
    this.items.update((list) =>
      list.filter((i) => i.status === 'queued' || i.status === 'uploading'),
    );
  }

  ngOnDestroy(): void {
    for (const sub of this.running.values()) sub.unsubscribe();
    this.running.clear();
  }

  private pump(): void {
    if (this.items().some((i) => i.status === 'uploading')) return;
    const next = this.items().find((i) => i.status === 'queued');
    if (next) this.start(next);
  }

  private start(item: QueueItem): void {
    this.patch(item.id, { status: 'uploading', progress: 0 });
    const file = item.file;
    if (!file) return;
    const upload$ = this.auth.ensureFreshToken(MIN_TOKEN_VALIDITY_MS).pipe(
      switchMap(() =>
        item.replaceDocumentId
          ? this.api.replace(item.kbId, item.replaceDocumentId, file)
          : this.api.upload(item.kbId, file),
      ),
      finalize(() => this.running.delete(item.id)),
    );
    this.running.set(
      item.id,
      upload$.subscribe({
        next: (event) => {
          if (event.kind === 'progress') this.patch(item.id, { progress: event.percent });
          else this.patch(item.id, {
              status: 'done',
              progress: 100,
              document: event.document,
              file: undefined,
            });
        },
        error: (e: unknown) => this.fail(item.id, e),
        complete: () => {
          if (this.find(item.id)?.status === 'done') this.bump();
          this.pump();
        },
      }),
    );
  }

  private fail(id: number, e: unknown): void {
    const err = asApiError(e);
    const mapped = err ? uploadErrorFor(err) : { key: 'errors.generic', retryable: true };
    this.patch(id, {
      status: 'error',
      errorKey: mapped.key,
      retryable: mapped.retryable,
      ...(mapped.retryable ? {} : { file: undefined }), // only a retry needs the File again
      correlationId: err ? correlationIdFor(err) : undefined,
      existingDocumentId: err?.existingDocumentId,
    });
    // A rejected first upload leaves an (empty, Failed) entry on the server: refresh the list for server errors.
    if (err && err.status >= 400) this.bump();
    this.pump();
  }

  private bump(): void {
    this.changes.update((n) => n + 1);
  }

  private find(id: number): QueueItem | undefined {
    return this.items().find((i) => i.id === id);
  }

  private patch(id: number, change: Partial<QueueItem>): void {
    this.items.update((list) => list.map((i) => (i.id === id ? { ...i, ...change } : i)));
  }
}
