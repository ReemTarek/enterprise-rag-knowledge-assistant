import { TestBed } from '@angular/core/testing';
import { provideI18nTesting } from '../../../core/i18n/i18n.testing';
import { Dropzone } from './dropzone';

describe('Dropzone', () => {
  function create(disabled = false) {
    TestBed.configureTestingModule({ providers: [provideI18nTesting()] });
    const fixture = TestBed.createComponent(Dropzone);
    fixture.componentRef.setInput('disabled', disabled);
    const picked: File[][] = [];
    fixture.componentInstance.filesPicked.subscribe((f) => picked.push(f));
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    return { fixture, el, picked };
  }
  const file = (n: string) => new File(['x'], n);

  it('Dropzone_IsKeyboardOperable_AndLabelled', async () => {
    const { fixture, el } = create();
    await fixture.whenStable();
    const button = el.querySelector<HTMLButtonElement>('button[data-testid="choose-files"]')!;
    // A real button: focusable and activated by Enter/Space without any key handler of our own.
    expect(button.tagName).toBe('BUTTON');
    expect(button.tabIndex).toBe(0);
    expect(button.textContent?.trim()).toBe('Choose files');
    const describedBy = button.getAttribute('aria-describedby')!;
    const hint = el.querySelector(`#${describedBy}`)!;
    expect(hint.textContent).toContain('25 MB');
    expect(hint.textContent).toContain('PDF');
    const input = el.querySelector<HTMLInputElement>('input[type="file"]')!;
    expect(input.multiple).toBe(true);
    expect(input.accept).toBe('.pdf,.docx,.txt');
    expect(input.getAttribute('aria-label')).toBeTruthy();
    const click = vi.spyOn(input, 'click');
    button.click();
    expect(click).toHaveBeenCalled();
  });

  it('Dropzone_Picker_EmitsSelectedFiles', () => {
    const { el, picked } = create();
    const input = el.querySelector<HTMLInputElement>('input[type="file"]')!;
    Object.defineProperty(input, 'files', { value: [file('a.pdf'), file('b.txt')] });
    input.dispatchEvent(new Event('change'));
    expect(picked).toHaveLength(1);
    expect(picked[0].map((f) => f.name)).toEqual(['a.pdf', 'b.txt']);
  });

  it('Dropzone_Drop_EmitsFiles_AndDragOverMarksZone', async () => {
    const { fixture, el, picked } = create();
    const zone = el.querySelector<HTMLElement>('[data-testid="dropzone"]')!;
    const over = new Event('dragover', { cancelable: true });
    zone.dispatchEvent(over);
    await fixture.whenStable();
    expect(over.defaultPrevented).toBe(true);
    expect(zone.classList.contains('over')).toBe(true);

    const drop = new Event('drop', { cancelable: true });
    Object.defineProperty(drop, 'dataTransfer', { value: { files: [file('c.docx')] } });
    zone.dispatchEvent(drop);
    await fixture.whenStable();
    expect(drop.defaultPrevented).toBe(true);
    expect(picked[0].map((f) => f.name)).toEqual(['c.docx']);
    expect(zone.classList.contains('over')).toBe(false);
  });

  it('Dropzone_DragLeaveToAChild_KeepsTheHighlight', async () => {
    const { fixture, el } = create();
    const zone = el.querySelector<HTMLElement>('[data-testid="dropzone"]')!;
    const child = zone.querySelector<HTMLElement>('p')!;
    zone.dispatchEvent(new Event('dragover', { cancelable: true }));
    await fixture.whenStable();
    expect(zone.classList.contains('over')).toBe(true);

    const toChild = new Event('dragleave');
    Object.defineProperty(toChild, 'relatedTarget', { value: child });
    zone.dispatchEvent(toChild);
    await fixture.whenStable();
    expect(zone.classList.contains('over')).toBe(true); // moved onto a child: no flicker

    const out = new Event('dragleave');
    Object.defineProperty(out, 'relatedTarget', { value: document.body });
    zone.dispatchEvent(out);
    await fixture.whenStable();
    expect(zone.classList.contains('over')).toBe(false);
  });

  it('Dropzone_DescribedBy_IsUniquePerInstance', () => {
    const a = create();
    const second = TestBed.createComponent(Dropzone);
    second.detectChanges();
    const idA = a.el.querySelector('button')!.getAttribute('aria-describedby');
    const idB = (second.nativeElement as HTMLElement)
      .querySelector('button')!
      .getAttribute('aria-describedby');
    expect(idA).toBeTruthy();
    expect(idA).not.toBe(idB);
  });

  it('Dropzone_Disabled_IgnoresDropAndDisablesButton', () => {
    const { el, picked } = create(true);
    const zone = el.querySelector<HTMLElement>('[data-testid="dropzone"]')!;
    const drop = new Event('drop', { cancelable: true });
    Object.defineProperty(drop, 'dataTransfer', { value: { files: [file('c.docx')] } });
    zone.dispatchEvent(drop);
    expect(picked).toHaveLength(0);
    expect(el.querySelector<HTMLButtonElement>('button')!.disabled).toBe(true);
  });
});
