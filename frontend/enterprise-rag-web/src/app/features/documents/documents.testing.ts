import { DocumentVersion, DocumentVersionStatus, KbDocument } from './documents.models';

export const DOC_ID = '33333333-3333-4333-8333-333333333333';
export const VERSION_ID = '44444444-4444-4444-8444-444444444444';

export function makeVersion(over: Partial<DocumentVersion> = {}): DocumentVersion {
  return {
    id: VERSION_ID,
    versionNumber: 1,
    originalFileName: 'policy.pdf',
    contentType: 'application/pdf',
    sizeBytes: 2048,
    sha256: 'ab'.repeat(32),
    status: 'Uploaded',
    errorCode: null,
    createdAt: '2026-12-01T10:00:00Z',
    ...over,
  };
}

export function makeDoc(over: Partial<KbDocument> = {}): KbDocument {
  const status: DocumentVersionStatus = over.status ?? 'Uploaded';
  return {
    id: DOC_ID,
    knowledgeBaseId: '11111111-1111-4111-8111-111111111111',
    title: 'Leave policy',
    currentVersionId: VERSION_ID,
    status,
    currentVersion: makeVersion({ status }),
    versionCount: 1,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-02T10:00:00Z',
    rowVersion: 'AAAAAAAAB9E=',
    versions: null,
    ...over,
  };
}

export const pagedDocs = (items: KbDocument[], over = {}) => ({
  items,
  page: 1,
  pageSize: 25,
  totalCount: items.length,
  failedCount: 0,
  ...over,
});

/** A File with a given size without allocating the bytes. */
export function fakeFile(name: string, size = 100, type = 'application/octet-stream'): File {
  const f = new File(['x'], name, { type });
  Object.defineProperty(f, 'size', { value: size });
  return f;
}
