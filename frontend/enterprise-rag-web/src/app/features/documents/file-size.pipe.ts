import { Pipe, PipeTransform } from '@angular/core';

const KIB = 1024;
const MIB = 1024 * 1024;

/** Locale-aware size (`2 kB`, `1.5 MB`, Arabic digits and units in `ar`); empty for an unknown size. */
export function formatBytes(bytes: number | null | undefined, locale: string): string {
  if (bytes === null || bytes === undefined) return '';
  const [value, unit] =
    bytes < KIB
      ? [bytes, 'byte']
      : bytes < MIB
        ? [bytes / KIB, 'kilobyte']
        : [bytes / MIB, 'megabyte'];
  return new Intl.NumberFormat(locale, {
    style: 'unit',
    unit,
    unitDisplay: 'short',
    maximumFractionDigits: unit === 'byte' ? 0 : 1,
  }).format(value);
}

@Pipe({ name: 'fileSize' })
export class FileSizePipe implements PipeTransform {
  transform(bytes: number | null | undefined, locale: string): string {
    return formatBytes(bytes, locale);
  }
}
