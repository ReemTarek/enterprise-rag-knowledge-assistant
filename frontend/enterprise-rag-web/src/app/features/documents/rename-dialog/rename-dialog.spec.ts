import { TestBed } from '@angular/core/testing';
import { MAT_DIALOG_DATA, MatDialogRef } from '@angular/material/dialog';
import { provideI18nTesting } from '../../../core/i18n/i18n.testing';
import { RenameDialog } from './rename-dialog';

describe('RenameDialog', () => {
  const close = vi.fn();
  function create(title = 'Old name') {
    close.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideI18nTesting(),
        { provide: MAT_DIALOG_DATA, useValue: { title } },
        { provide: MatDialogRef, useValue: { close } },
      ],
    });
    const f = TestBed.createComponent(RenameDialog);
    f.detectChanges();
    return f;
  }
  const input = (f: ReturnType<typeof create>) =>
    (f.nativeElement as HTMLElement).querySelector<HTMLInputElement>('input')!;
  const type = async (f: ReturnType<typeof create>, v: string) => {
    input(f).value = v;
    input(f).dispatchEvent(new Event('input'));
    await f.whenStable();
    f.detectChanges();
  };
  const submit = (f: ReturnType<typeof create>) =>
    (f.nativeElement as HTMLElement)
      .querySelector<HTMLButtonElement>('[data-testid="rename-save"]')!
      .click();

  it('RenameDialog_PrefillsTitle_AndReturnsTrimmedValue', async () => {
    const f = create();
    expect(input(f).value).toBe('Old name');
    await type(f, '  New name  ');
    submit(f);
    expect(close).toHaveBeenCalledWith('New name');
  });

  it('RenameDialog_BlankOrTooLong_IsRejected', async () => {
    const f = create();
    await type(f, '   ');
    submit(f);
    expect(close).not.toHaveBeenCalled();
    await type(f, 'x'.repeat(256));
    submit(f);
    expect(close).not.toHaveBeenCalled();
  });

  it('RenameDialog_Unchanged_ClosesWithoutResult', () => {
    const f = create();
    submit(f);
    expect(close).toHaveBeenCalledWith(undefined);
  });
});
