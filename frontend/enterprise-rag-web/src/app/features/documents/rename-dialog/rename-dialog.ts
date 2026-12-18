import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MAT_DIALOG_DATA, MatDialogModule, MatDialogRef } from '@angular/material/dialog';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { TranslocoPipe } from '@jsverse/transloco';
import { notBlank } from '../../../shared/validators/not-blank';
import { TITLE_MAX_LENGTH } from '../documents.models';

export interface RenameDialogData {
  title: string;
}

/** Closes with the new trimmed title, or `undefined` when cancelled or unchanged. */
@Component({
  selector: 'app-rename-dialog',
  imports: [
    ReactiveFormsModule,
    MatButtonModule,
    MatDialogModule,
    MatFormFieldModule,
    MatInputModule,
    TranslocoPipe,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <h2 mat-dialog-title>{{ 'documents.rename.title' | transloco }}</h2>
    <form [formGroup]="form" (ngSubmit)="submit()" novalidate>
      <mat-dialog-content>
        <mat-form-field class="full">
          <mat-label>{{ 'documents.rename.label' | transloco }}</mat-label>
          <input matInput formControlName="title" autocomplete="off" required />
          @if (form.controls.title.hasError('required')) {
            <mat-error>{{ 'documents.rename.required' | transloco }}</mat-error>
          } @else if (form.controls.title.hasError('maxlength')) {
            <mat-error>{{ 'documents.rename.maxLength' | transloco }}</mat-error>
          }
        </mat-form-field>
      </mat-dialog-content>
      <mat-dialog-actions align="end">
        <button mat-button type="button" (click)="ref.close(undefined)">
          {{ 'common.cancel' | transloco }}
        </button>
        <button mat-flat-button type="submit" data-testid="rename-save">
          {{ 'common.save' | transloco }}
        </button>
      </mat-dialog-actions>
    </form>
  `,
  styles: `
    .full {
      inline-size: 100%;
    }
  `,
})
export class RenameDialog {
  protected readonly ref = inject<MatDialogRef<RenameDialog, string | undefined>>(MatDialogRef);
  private readonly data = inject<RenameDialogData>(MAT_DIALOG_DATA);

  protected readonly form = inject(FormBuilder).nonNullable.group({
    title: [this.data.title, [notBlank, Validators.maxLength(TITLE_MAX_LENGTH)]],
  });

  protected submit(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const title = this.form.getRawValue().title.trim();
    this.ref.close(title === this.data.title ? undefined : title);
  }
}
