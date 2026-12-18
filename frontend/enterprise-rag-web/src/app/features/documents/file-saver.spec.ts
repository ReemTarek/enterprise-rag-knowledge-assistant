import { TestBed } from '@angular/core/testing';
import { FileSaver } from './file-saver';

describe('FileSaver', () => {
  afterEach(() => vi.restoreAllMocks());

  it('FileSaver_Save_StripsBidiControlCharsFromTheDownloadName', () => {
    Object.assign(URL, { createObjectURL: () => 'blob:abc', revokeObjectURL: vi.fn() });
    const names: string[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      names.push(this.download);
    });
    TestBed.inject(FileSaver).save(new Blob(['x']), 'invoice\u202Efdp.exe\u2066\u2069');
    expect(names).toEqual(['invoicefdp.exe']);
  });

  it('FileSaver_Save_UsesObjectUrlAnchor_AndRevokesImmediately', () => {
    const create = vi.fn(() => 'blob:abc');
    const revoke = vi.fn();
    Object.assign(URL, { createObjectURL: create, revokeObjectURL: revoke });
    const clicked: { download: string; href: string }[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      clicked.push({ download: this.download, href: this.href });
    });
    TestBed.inject(FileSaver).save(new Blob(['x']), 'a b.pdf');
    expect(clicked).toEqual([{ download: 'a b.pdf', href: 'blob:abc' }]);
    expect(revoke).toHaveBeenCalledWith('blob:abc');
    expect(document.querySelector('a[download]')).toBeNull(); // the temporary anchor is removed
  });
});
