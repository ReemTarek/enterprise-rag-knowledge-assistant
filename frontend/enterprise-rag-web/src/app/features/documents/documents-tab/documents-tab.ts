import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatDialog } from '@angular/material/dialog';
import { MatPaginatorIntl, MatPaginatorModule, PageEvent } from '@angular/material/paginator';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSnackBar } from '@angular/material/snack-bar';
import { TranslocoPipe, TranslocoService } from '@jsverse/transloco';
import { Subscription, filter, switchMap } from 'rxjs';
import { asApiError, correlationIdFor, messageKeyFor } from '../../../core/api/error-message';
import '../../../core/i18n/locale-data';
import { LanguageService } from '../../../core/i18n/language.service';
import { isolate } from '../../../shared/bidi/isolate';
import { ConfirmDialog, ConfirmDialogData } from '../../../shared/confirm-dialog/confirm-dialog';
import { ErrorBanner } from '../../../shared/error-banner/error-banner';
import { TranslatedPaginatorIntl } from '../../../shared/translated-paginator-intl';
import { KbRole } from '../../knowledge-bases/kb.models';
import { DocumentsApi } from '../documents.api';
import { ACCEPT_ATTRIBUTE, KbDocument, fileTypeOf, isFailedUpload } from '../documents.models';
import { FileSaver } from '../file-saver';
import { FileSizePipe } from '../file-size.pipe';
import { RenameDialog, RenameDialogData } from '../rename-dialog/rename-dialog';
import { Dropzone } from '../upload/dropzone';
import { QueueItem, QueueStatus, UploadQueue } from '../upload-queue.service';
import {
  VersionHistoryDialog,
  VersionHistoryDialogData,
  VersionHistoryDialogResult,
} from '../version-history-dialog/version-history-dialog';

type ListState = 'loading' | 'ready' | 'error';

/** A document whose upload the server has not finished (or noticed was abandoned) is re-read until it settles. */
const SETTLE_POLL_MS = 1500;
const SETTLE_POLL_MAX = 10;
const isUnsettled = (d: KbDocument): boolean => d.status === 'Pending' || d.status === 'Uploading';
/** Why the user must reload: the document changed elsewhere (412) or the version header was missing (428). */
type ConflictKind = 'changed' | 'required';

/**
 * Documents of one knowledge base: list, upload queue, versions, rename, delete, download.
 *
 * Roles: Viewers get a read-only list (download, versions); Editors and Owners also get the upload, replace, rename
 * and delete controls. Controls a role may not use are not rendered (not just disabled). This is presentation only:
 * the server enforces every rule, and a 403 on any action removes the mutating controls here as well.
 *
 * A rejected first upload leaves an empty `Failed` document entry on the server. The server leaves those out of the
 * list (and its total) unless `includeFailed` is sent; the notice count comes from the server too. A toggle asks for
 * them, so they can still be found and deleted.
 */
@Component({
  selector: 'app-documents-tab',
  imports: [
    DatePipe,
    MatButtonModule,
    MatCheckboxModule,
    MatPaginatorModule,
    MatProgressBarModule,
    TranslocoPipe,
    Dropzone,
    ErrorBanner,
    FileSizePipe,
  ],
  providers: [UploadQueue, { provide: MatPaginatorIntl, useClass: TranslatedPaginatorIntl }],
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '(document:dragover)': 'onDocumentDrag($event)',
    '(document:drop)': 'onDocumentDrag($event)',
  },
  styleUrl: './documents-tab.scss',
  templateUrl: './documents-tab.html',
})
export class DocumentsTab {
  readonly kbId = input.required<string>();
  /** The caller's role in this knowledge base (from the KB detail); never trusted for authorization. */
  readonly role = input.required<KbRole>();

  private readonly api = inject(DocumentsApi);
  private readonly saver = inject(FileSaver);
  private readonly dialog = inject(MatDialog);
  private readonly snack = inject(MatSnackBar);
  private readonly transloco = inject(TranslocoService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  protected readonly queue = inject(UploadQueue);
  protected readonly lang = inject(LanguageService).current;

  protected readonly accept = ACCEPT_ATTRIBUTE;
  protected readonly pageSizes = [10, 25, 50];
  protected readonly state = signal<ListState>('loading');
  protected readonly items = signal<KbDocument[]>([]);
  protected readonly total = signal(0);
  protected readonly pageIndex = signal(0);
  protected readonly pageSize = signal(25);
  protected readonly showFailed = signal(false);
  /** Set when the server answered 403: the role is lower than the UI assumed; mutating controls go away. */
  protected readonly denied = signal(false);
  protected readonly conflict = signal<ConflictKind | null>(null);
  /** Document with an action in flight (download/rename/delete): its buttons are disabled. */
  protected readonly busyId = signal<string | null>(null);
  protected readonly errorKey = signal('errors.generic');
  protected readonly correlationId = signal<string | undefined>(undefined);
  protected readonly actionErrorKey = signal<string | null>(null);

  protected readonly canWrite = computed(() => this.role() !== 'Viewer' && !this.denied());
  /** Failed first uploads in the knowledge base, as counted by the server (not just the loaded page). */
  protected readonly failedCount = signal(0);
  /** Text for the polite live region: upload state changes. */
  protected readonly announcement = signal('');
  protected readonly isFailedUpload = isFailedUpload;
  protected readonly isolate = isolate;
  protected readonly fileTypeOf = fileTypeOf;
  /** Plural form of the failed-uploads notice for the active language (CLDR category, keyed per category). */
  protected readonly failedNoticeKey = computed(() => {
    const category = new Intl.PluralRules(this.lang()).select(this.failedCount());
    return `documents.failed.${this.showFailed() ? 'shown' : 'hidden'}.${category}`;
  });
  protected readonly hasQueue = computed(() => this.queue.items().length > 0);

  private request?: Subscription;
  private settleTimer?: ReturnType<typeof setTimeout>;
  private settlePolls = 0;
  private loadedFor = '';
  private readonly seenStatus = new Map<number, QueueStatus>();

  constructor() {
    this.destroyRef.onDestroy(() => {
      this.request?.unsubscribe();
      clearTimeout(this.settleTimer);
    });
    // (Re)load when the knowledge base changes.
    effect(() => {
      const kb = this.kbId();
      untracked(() => {
        if (kb === this.loadedFor) return;
        this.loadedFor = kb;
        this.pageIndex.set(0);
        this.denied.set(false);
        this.queue.cancelAll();
        this.load();
      });
    });
    // Announce upload state changes (started, finished, failed, cancelled) to assistive technology.
    effect(() => {
      const items = this.queue.items();
      untracked(() => this.announce(items));
    });
    // An upload settled (done, failed on the server, or cancelled mid-flight): the list may have changed.
    effect(() => {
      const changes = this.queue.changes();
      if (changes > 0) untracked(() => this.load(true));
    });
  }

  protected load(quiet = false, settlePoll = false): void {
    this.request?.unsubscribe();
    clearTimeout(this.settleTimer);
    if (!settlePoll) this.settlePolls = 0;
    if (!quiet) this.state.set('loading');
    this.request = this.api
      .list(this.kbId(), this.pageIndex() + 1, this.pageSize(), undefined, this.showFailed())
      .subscribe({
        next: (paged) => {
          // The page vanished (its last row was deleted): step back to the last page that still exists.
          if (paged.items.length === 0 && this.pageIndex() > 0) {
            const last = Math.max(0, Math.ceil(paged.totalCount / this.pageSize()) - 1);
            this.pageIndex.set(Math.min(this.pageIndex() - 1, last));
            this.load(true, settlePoll);
            return;
          }
          this.items.set(paged.items);
          this.total.set(paged.totalCount);
          this.failedCount.set(paged.failedCount ?? 0);
          this.state.set('ready');
          this.pollWhileUnsettled(paged.items);
        },
        error: (e: unknown) => {
          const err = asApiError(e);
          this.correlationId.set(err ? correlationIdFor(err) : undefined);
          if (quiet && this.state() === 'ready') {
            // A background refresh failed: keep what is on screen and say so, instead of replacing the list.
            this.actionErrorKey.set(err ? messageKeyFor(err) : 'errors.generic');
            return;
          }
          this.errorKey.set(err ? messageKeyFor(err) : 'errors.generic');
          this.state.set('error');
        },
      });
  }

  /**
   * A cancelled upload is only noticed by the server a moment after the browser aborts it, so the refresh that follows
   * the cancel can still show the document as Uploading. Read the list again a few times until nothing is unsettled.
   */
  private pollWhileUnsettled(items: readonly KbDocument[]): void {
    if (!items.some(isUnsettled) || this.settlePolls >= SETTLE_POLL_MAX) return;
    this.settleTimer = setTimeout(() => {
      this.settlePolls++;
      this.load(true, true);
    }, SETTLE_POLL_MS);
  }

  protected reload(): void {
    this.conflict.set(null);
    this.actionErrorKey.set(null);
    this.load(true);
  }

  protected onPage(event: PageEvent): void {
    this.pageIndex.set(event.pageIndex);
    this.pageSize.set(event.pageSize);
    this.load();
  }

  protected toggleFailed(shown: boolean): void {
    this.showFailed.set(shown);
    this.pageIndex.set(0);
    this.load(true);
  }

  /** A file dropped outside the dropzone would make the browser open it and leave the app: swallow file drags. */
  protected onDocumentDrag(event: Event): void {
    const types = (event as DragEvent).dataTransfer?.types;
    if (!types || !Array.from(types).includes('Files')) return;
    event.preventDefault();
    const transfer = (event as DragEvent).dataTransfer;
    if (event.type === 'dragover' && transfer) transfer.dropEffect = 'none';
  }

  // --- upload ---------------------------------------------------------------------------------------------------

  protected onFiles(files: File[]): void {
    if (!this.canWrite()) return;
    this.queue.add(this.kbId(), files);
  }

  protected cancelUpload(id: number): void {
    this.queue.cancel(id);
    this.restoreFocus(() => this.queueButton(id, 'dismiss-upload'));
  }

  protected retryUpload(id: number): void {
    this.queue.retry(id);
    this.restoreFocus(() => this.queueButton(id, 'cancel-upload'));
  }

  protected dismissUpload(id: number): void {
    const list = this.queue.items();
    const index = list.findIndex((i) => i.id === id);
    const neighbour = list[index + 1] ?? list[index - 1];
    this.queue.dismiss(id);
    this.restoreFocus(() => (neighbour ? this.queueButton(neighbour.id) : null));
  }

  protected clearFinished(): void {
    this.queue.clearFinished();
    this.restoreFocus(() => null);
  }

  protected onReplaceFile(doc: KbDocument, input: HTMLInputElement): void {
    const file = input.files?.[0];
    input.value = '';
    if (file && this.canWrite()) this.queue.add(this.kbId(), [file], doc.id);
  }

  // --- versions, download -----------------------------------------------------------------------------------------

  protected openVersions(documentId: string, title?: string): void {
    const data: VersionHistoryDialogData = {
      kbId: this.kbId(),
      documentId,
      title,
      canWrite: this.canWrite(),
    };
    this.dialog
      .open<VersionHistoryDialog, VersionHistoryDialogData, VersionHistoryDialogResult>(
        VersionHistoryDialog,
        { data, width: '860px', maxWidth: '95vw', autoFocus: 'dialog' },
      )
      .afterClosed()
      .subscribe((result) => {
        if (result?.replaceFile && this.canWrite())
          this.queue.add(this.kbId(), [result.replaceFile], documentId);
      });
  }

  protected download(doc: KbDocument): void {
    const version = doc.currentVersion;
    if (!version || this.busyId()) return;
    this.busyId.set(doc.id);
    this.actionErrorKey.set(null);
    this.api.download(this.kbId(), doc.id, version.id).subscribe({
      next: (blob) => {
        this.busyId.set(null);
        this.saver.save(blob, version.originalFileName);
      },
      error: (e: unknown) => this.onActionError(e),
    });
  }

  // --- rename (If-Match / ETag) -------------------------------------------------------------------------------------

  protected rename(doc: KbDocument): void {
    if (!this.canWrite() || this.busyId()) return;
    this.dialog
      .open<RenameDialog, RenameDialogData, string | undefined>(RenameDialog, {
        data: { title: doc.title },
        width: '520px',
        maxWidth: '95vw',
      })
      .afterClosed()
      .pipe(
        filter((title): title is string => !!title),
        switchMap((title) => {
          this.busyId.set(doc.id);
          this.actionErrorKey.set(null);
          this.conflict.set(null);
          // The row version of the list entry is the document's ETag (`"<rowVersion>"`).
          return this.api.rename(this.kbId(), doc.id, title, `"${doc.rowVersion}"`);
        }),
      )
      .subscribe({
        next: ({ document }) => {
          this.busyId.set(null);
          this.items.update((list) => list.map((d) => (d.id === document.id ? document : d)));
          this.snack.open(this.transloco.translate('documents.renamed'), undefined, {
            duration: 3000,
          });
        },
        error: (e: unknown) => this.onActionError(e),
      });
  }

  // --- delete ---------------------------------------------------------------------------------------------------

  protected delete(doc: KbDocument): void {
    if (!this.canWrite() || this.busyId()) return;
    const data: ConfirmDialogData = {
      title: this.transloco.translate('documents.delete.title'),
      message: this.transloco.translate('documents.delete.message', { name: isolate(doc.title) }),
      confirmLabel: this.transloco.translate('common.delete'),
    };
    this.dialog
      .open<ConfirmDialog, ConfirmDialogData, boolean>(ConfirmDialog, { data })
      .afterClosed()
      .pipe(
        filter((ok) => ok === true),
        switchMap(() => {
          this.busyId.set(doc.id);
          this.actionErrorKey.set(null);
          return this.api.delete(this.kbId(), doc.id);
        }),
      )
      .subscribe({
        next: () => {
          this.busyId.set(null);
          this.snack.open(this.transloco.translate('documents.deleted'), undefined, {
            duration: 3000,
          });
          this.load(true);
        },
        error: (e: unknown) => this.onActionError(e),
      });
  }

  private announce(items: readonly QueueItem[]): void {
    const messages: string[] = [];
    const seen = new Set<number>();
    for (const item of items) {
      seen.add(item.id);
      const previous = this.seenStatus.get(item.id);
      this.seenStatus.set(item.id, item.status);
      if (previous === item.status || item.status === 'queued') continue;
      messages.push(
        this.transloco.translate(`documents.queue.announce.${item.status}`, {
          name: isolate(item.name),
        }),
      );
    }
    for (const id of this.seenStatus.keys()) if (!seen.has(id)) this.seenStatus.delete(id);
    if (messages.length > 0) this.announcement.set(messages.join(' '));
  }

  /** A queue button of one item (the first one when `testId` is omitted). */
  private queueButton(id: number, testId?: string): HTMLElement | null {
    const row = this.host.querySelector(`[data-queue-id="${id}"]`);
    const selector = testId ? `[data-testid="${testId}"]` : 'button';
    return (
      row?.querySelector<HTMLElement>(selector) ?? row?.querySelector<HTMLElement>('button') ?? null
    );
  }

  /**
   * The button that was just used disappears (or its item does): after the next render, focus the preferred element,
   * else the file picker, else the heading, so keyboard focus never drops to the page start.
   */
  private restoreFocus(preferred: () => HTMLElement | null): void {
    afterNextRender(
      () => {
        const active = document.activeElement;
        if (active && active !== document.body && this.host.contains(active)) return;
        const target =
          preferred() ??
          this.host.querySelector<HTMLElement>('[data-testid="choose-files"]') ??
          this.host.querySelector<HTMLElement>('h2');
        target?.focus();
      },
      { injector: this.injector },
    );
  }

  private onActionError(e: unknown): void {
    this.busyId.set(null);
    const err = asApiError(e);
    switch (err?.status) {
      case 412:
        this.conflict.set('changed');
        return;
      case 428:
        this.conflict.set('required');
        return;
      case 404:
        // Gone (deleted elsewhere): the list is stale, same message as any missing item.
        this.actionErrorKey.set('errors.notFound');
        this.load(true);
        return;
      case 403:
        this.denied.set(true);
        this.actionErrorKey.set('errors.forbidden');
        return;
      default:
        this.actionErrorKey.set(err ? messageKeyFor(err) : 'errors.generic');
        this.correlationId.set(err ? correlationIdFor(err) : undefined);
    }
  }
}
