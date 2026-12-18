import { ChangeDetectionStrategy, Component, input, output, signal } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { TranslocoPipe } from '@jsverse/transloco';
import { ACCEPT_ATTRIBUTE } from '../documents.models';

let nextId = 0;

/**
 * File picker plus drop target. The picker is a real button (focusable, Enter/Space) that opens the hidden native
 * file input; drag and drop is an addition for pointer users, never the only way. Emits the chosen files; checking
 * them is the caller's business.
 */
@Component({
  selector: 'app-dropzone',
  imports: [MatButtonModule, TranslocoPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  styleUrl: './dropzone.scss',
  template: `
    <div
      class="zone"
      data-testid="dropzone"
      role="group"
      [class.over]="over()"
      [attr.aria-label]="'documents.dropzone.label' | transloco"
      (dragenter)="onDrag($event)"
      (dragover)="onDrag($event)"
      (dragleave)="onLeave($event)"
      (drop)="onDrop($event)"
    >
      <p class="drop-text">{{ 'documents.dropzone.drop' | transloco }}</p>
      <button
        mat-flat-button
        type="button"
        data-testid="choose-files"
        [attr.aria-describedby]="limitsId"
        [disabled]="disabled()"
        (click)="fileInput.click()"
      >
        {{ 'documents.dropzone.choose' | transloco }}
      </button>
      <p [id]="limitsId" class="limits">{{ 'documents.dropzone.limits' | transloco }}</p>
      <input
        #fileInput
        type="file"
        hidden
        multiple
        [accept]="accept"
        [attr.aria-label]="'documents.dropzone.input' | transloco"
        [disabled]="disabled()"
        (change)="onPicked(fileInput)"
      />
    </div>
  `,
})
export class Dropzone {
  readonly disabled = input(false);
  readonly filesPicked = output<File[]>();

  protected readonly accept = ACCEPT_ATTRIBUTE;
  protected readonly over = signal(false);
  protected readonly limitsId = `dropzone-limits-${nextId++}`;

  protected onDrag(event: Event): void {
    if (this.disabled()) return;
    event.preventDefault(); // marks the zone as a valid drop target
    this.over.set(true);
  }

  /** Moving over a child element fires dragleave on the zone too: only a real exit clears the highlight. */
  protected onLeave(event: Event): void {
    const zone = event.currentTarget as Node | null;
    const next = (event as DragEvent).relatedTarget;
    if (zone && next instanceof Node && zone.contains(next)) return;
    this.over.set(false);
  }

  protected onDrop(event: Event): void {
    event.preventDefault(); // never let the browser navigate to the dropped file
    this.over.set(false);
    if (this.disabled()) return;
    const files = (event as DragEvent).dataTransfer?.files;
    if (files && files.length > 0) this.filesPicked.emit(Array.from(files));
  }

  protected onPicked(input: HTMLInputElement): void {
    const files = input.files ? Array.from(input.files) : [];
    input.value = ''; // the same file can be chosen again
    if (files.length > 0) this.filesPicked.emit(files);
  }
}
