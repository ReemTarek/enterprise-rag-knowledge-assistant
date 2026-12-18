import { Paged } from '../knowledge-bases/kb.models';

/** Version statuses exactly as the API serialises them (docs/API_DESIGN.md "Documents"). */
export const DOCUMENT_VERSION_STATUSES = [
  'Pending',
  'Uploading',
  'Uploaded',
  'Processing',
  'Indexed',
  'Failed',
  'Deleting',
  'Deleted',
] as const;
export type DocumentVersionStatus = (typeof DOCUMENT_VERSION_STATUSES)[number];

export interface DocumentVersion {
  id: string;
  versionNumber: number;
  originalFileName: string;
  contentType: string;
  sizeBytes: number | null;
  sha256: string | null;
  status: DocumentVersionStatus;
  errorCode: string | null;
  createdAt: string;
}

/** `DocumentDto`. `versions` (newest first) is only filled by the details route. */
export interface KbDocument {
  id: string;
  knowledgeBaseId: string;
  title: string;
  currentVersionId: string | null;
  /** Status of the current version (the latest one when none is current). */
  status: DocumentVersionStatus;
  currentVersion: DocumentVersion | null;
  versionCount: number;
  createdAt: string;
  updatedAt: string | null;
  rowVersion: string;
  versions?: DocumentVersion[] | null;
}

/** The document page. `failedCount` is how many failed first uploads the knowledge base holds (shown or not). */
export interface DocumentList extends Paged<KbDocument> {
  failedCount: number;
}

export interface DocumentWithEtag {
  document: KbDocument;
  /** Raw `ETag` header (strong, quoted); sent back verbatim as `If-Match`. */
  etag: string;
}

export type UploadEvent =
  { kind: 'progress'; percent: number } | { kind: 'done'; document: KbDocument; etag: string };

/** Mirrors the server defaults (`Storage:MaxFileSizeBytes`). A convenience only: the server decides. */
export const MAX_FILE_BYTES = 25 * 1024 * 1024;
export const ALLOWED_EXTENSIONS = ['pdf', 'docx', 'txt'] as const;
export const ACCEPT_ATTRIBUTE = ALLOWED_EXTENSIONS.map((e) => `.${e}`).join(',');
export const TITLE_MAX_LENGTH = 255;

/** A document whose only version failed: the empty row a rejected first upload leaves behind. */
export const isFailedUpload = (d: KbDocument): boolean =>
  d.status === 'Failed' && d.versionCount <= 1;

/** A version that has a stored object the API can stream. */
export const isDownloadable = (v: DocumentVersion): boolean =>
  v.sizeBytes !== null &&
  v.status !== 'Failed' &&
  v.status !== 'Pending' &&
  v.status !== 'Uploading' &&
  v.status !== 'Deleting' &&
  v.status !== 'Deleted';

/** Upper-case extension of a file name for the type chip (`PDF`), or an empty string. */
export function fileTypeOf(name: string | undefined): string {
  const dot = name?.lastIndexOf('.') ?? -1;
  return name && dot >= 0 ? name.slice(dot + 1).toUpperCase() : '';
}
