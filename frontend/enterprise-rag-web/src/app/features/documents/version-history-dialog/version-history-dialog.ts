import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MAT_DIALOG_DATA, MatDialogModule, MatDialogRef } from '@angular/material/dialog';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { TranslocoPipe } from '@jsverse/transloco';
import { asApiError, correlationIdFor, messageKeyFor } from '../../../core/api/error-message';
import '../../../core/i18n/locale-data';
import { LanguageService } from '../../../core/i18n/language.service';
import { isolate } from '../../../shared/bidi/isolate';
import { ErrorBanner } from '../../../shared/error-banner/error-banner';
import { DocumentsApi } from '../documents.api';
import { ACCEPT_ATTRIBUTE, DocumentVersion, isDownloadable } from '../documents.models';
import { FileSaver } from '../file-saver';
import { FileSizePipe } from '../file-size.pipe';

export interface VersionHistoryDialogData {
  kbId: string;
  documentId: string;
  /** Display title for the heading (the caller may not know it, e.g. the link from a duplicate error). */
  title?: string;
  canWrite: boolean;
}

/** Closed with `{ replaceFile }` when an editor picked a file for a new version (the opener queues the upload). */
export interface VersionHistoryDialogResult {
  replaceFile: File;
}

type State = 'loading' | 'ready' | 'notFound' | 'error';

@Component({
  selector: 'app-version-history-dialog',
  imports: [
    DatePipe,
    MatButtonModule,
    MatDialogModule,
    MatProgressBarModule,
    TranslocoPipe,
    ErrorBanner,
    FileSizePipe,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  styleUrl: './version-history-dialog.scss',
  templateUrl: './version-history-dialog.html',
})
export class VersionHistoryDialog {
  private readonly api = inject(DocumentsApi);
  private readonly saver = inject(FileSaver);
  protected readonly ref =
    inject<MatDialogRef<VersionHistoryDialog, VersionHistoryDialogResult>>(MatDialogRef);
  protected readonly data = inject<VersionHistoryDialogData>(MAT_DIALOG_DATA);
  protected readonly lang = inject(LanguageService).current;
  protected readonly isolate = isolate;

  protected readonly accept = ACCEPT_ATTRIBUTE;
  protected readonly state = signal<State>('loading');
  protected readonly title = signal(this.data.title ?? '');
  protected readonly versions = signal<DocumentVersion[]>([]);
  protected readonly currentVersionId = signal<string | null>(null);
  protected readonly errorKey = signal('errors.generic');
  protected readonly correlationId = signal<string | undefined>(undefined);
  protected readonly downloading = signal<string | null>(null);
  protected readonly isDownloadable = isDownloadable;

  constructor() {
    this.load();
  }

  protected load(): void {
    this.state.set('loading');
    this.api.get(this.data.kbId, this.data.documentId).subscribe({
      next: ({ document }) => {
        this.title.set(document.title);
        this.versions.set(
          document.versions ?? (document.currentVersion ? [document.currentVersion] : []),
        );
        this.currentVersionId.set(document.currentVersionId);
        this.state.set('ready');
      },
      error: (e: unknown) => this.onError(e),
    });
  }

  protected download(version: DocumentVersion): void {
    if (this.downloading()) return;
    this.downloading.set(version.id);
    this.errorKey.set('errors.generic');
    this.api.download(this.data.kbId, this.data.documentId, version.id).subscribe({
      next: (blob) => {
        this.downloading.set(null);
        this.saver.save(blob, version.originalFileName);
      },
      error: (e: unknown) => {
        this.downloading.set(null);
        this.onError(e, true);
      },
    });
  }

  protected replace(input: HTMLInputElement): void {
    const file = input.files?.[0];
    input.value = '';
    if (file && this.data.canWrite) this.ref.close({ replaceFile: file });
  }

  private onError(e: unknown, keepList = false): void {
    const err = asApiError(e);
    if (!keepList && err && (err.status === 404 || err.status === 403)) {
      this.state.set('notFound');
      return;
    }
    this.errorKey.set(err ? messageKeyFor(err) : 'errors.generic');
    this.correlationId.set(err ? correlationIdFor(err) : undefined);
    this.state.set(keepList ? 'ready' : 'error');
    if (keepList) this.actionError.set(true);
  }

  protected readonly actionError = signal(false);
}
