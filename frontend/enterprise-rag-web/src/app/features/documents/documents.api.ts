import { HttpEventType, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, filter, map } from 'rxjs';
import { ApiClientService } from '../../core/api/api-client.service';
import {
  DocumentList,
  DocumentVersionStatus,
  DocumentWithEtag,
  KbDocument,
  UploadEvent,
} from './documents.models';

const base = (kbId: string) => `/api/knowledge-bases/${encodeURIComponent(kbId)}/documents`;
const one = (kbId: string, docId: string) => `${base(kbId)}/${encodeURIComponent(docId)}`;

/** Document endpoints (docs/API_DESIGN.md "Documents"). Errors arrive as ApiError. */
@Injectable({ providedIn: 'root' })
export class DocumentsApi {
  private readonly api = inject(ApiClientService);

  list(
    kbId: string,
    page: number,
    pageSize: number,
    status?: DocumentVersionStatus,
    includeFailed = false,
  ): Observable<DocumentList> {
    return this.api.get<DocumentList>(base(kbId), {
      params: {
        page,
        pageSize,
        ...(status ? { status } : {}),
        ...(includeFailed ? { includeFailed: true } : {}),
      },
    });
  }

  get(kbId: string, docId: string): Observable<DocumentWithEtag> {
    return this.api.getResponse<KbDocument>(one(kbId, docId)).pipe(map(withEtag));
  }

  /** The multipart body puts `title` BEFORE `file`: the server streams the file part and needs the title first. */
  upload(kbId: string, file: File, title?: string): Observable<UploadEvent> {
    const form = new FormData();
    if (title) form.append('title', title);
    form.append('file', file, file.name);
    return this.sendForm(base(kbId), form);
  }

  /** Adds a new version to an existing document. */
  replace(kbId: string, docId: string, file: File): Observable<UploadEvent> {
    const form = new FormData();
    form.append('file', file, file.name);
    return this.sendForm(`${one(kbId, docId)}/versions`, form);
  }

  /** `etag` is sent verbatim as `If-Match` (quotes included). 412 means the document changed meanwhile. */
  rename(kbId: string, docId: string, title: string, etag: string): Observable<DocumentWithEtag> {
    return this.api
      .patchResponse<KbDocument>(one(kbId, docId), { title }, { ifMatch: etag })
      .pipe(map(withEtag));
  }

  delete(kbId: string, docId: string): Observable<void> {
    return this.api.delete(one(kbId, docId));
  }

  /** The file as a Blob, fetched with the bearer header (no token in any URL). */
  download(kbId: string, docId: string, versionId: string): Observable<Blob> {
    return this.api
      .getBlob(`${one(kbId, docId)}/versions/${encodeURIComponent(versionId)}/content`)
      .pipe(map((res) => res.body ?? new Blob()));
  }

  private sendForm(url: string, form: FormData): Observable<UploadEvent> {
    return this.api.postFormWithProgress<KbDocument>(url, form).pipe(
      map((event): UploadEvent | null => {
        if (event.type === HttpEventType.UploadProgress) {
          const percent = event.total
            ? Math.min(100, Math.round((event.loaded / event.total) * 100))
            : 0;
          return { kind: 'progress', percent };
        }
        if (event.type === HttpEventType.Response) return { kind: 'done', ...withEtag(event) };
        return null;
      }),
      filter((e): e is UploadEvent => e !== null),
    );
  }
}

function withEtag(res: HttpResponse<KbDocument>): DocumentWithEtag {
  const document = res.body;
  if (!document) throw new Error('Empty document response');
  return { document, etag: res.headers.get('ETag') ?? `"${document.rowVersion}"` };
}
