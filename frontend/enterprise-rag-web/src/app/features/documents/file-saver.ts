import { Injectable } from '@angular/core';

/**
 * Hands a downloaded Blob to the browser as a file: object URL on a temporary `a[download]`, revoked right after the
 * click so the bytes are not retained. The URL never leaves the page and carries no credentials.
 */
/** Bidi controls that could make `fdp.exe` display as `exe.pdf` in the save dialog or a file manager. */
const BIDI_CONTROLS = /[\u202A-\u202E\u2066-\u2069]/g;

@Injectable({ providedIn: 'root' })
export class FileSaver {
  save(blob: Blob, fileName: string): void {
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = fileName.replace(BIDI_CONTROLS, '') || 'download';
    anchor.rel = 'noopener';
    anchor.hidden = true;
    document.body.appendChild(anchor);
    try {
      anchor.click();
    } finally {
      anchor.remove();
      URL.revokeObjectURL(url);
    }
  }
}
