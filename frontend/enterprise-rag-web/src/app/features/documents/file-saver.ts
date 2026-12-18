import { Injectable } from '@angular/core';

/**
 * Hands a downloaded Blob to the browser as a file: object URL on a temporary `a[download]`, revoked right after the
 * click so the bytes are not retained. The URL never leaves the page and carries no credentials.
 */
@Injectable({ providedIn: 'root' })
export class FileSaver {
  save(blob: Blob, fileName: string): void {
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = fileName;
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
