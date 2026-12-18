import { crc32, deflateRawSync } from 'node:zlib';
import { randomBytes } from 'node:crypto';

/**
 * In-memory generators for the upload specs: no binary fixture is committed. Every call returns different bytes (the
 * server rejects a second file with the same content in one knowledge base), unless `seed` is given.
 */

export interface TestFile {
  name: string;
  mimeType: string;
  buffer: Buffer;
}

export const PDF_TYPE = 'application/pdf';
export const DOCX_TYPE = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
export const MB = 1024 * 1024;

/** A minimal, structurally valid one-page PDF whose content stream carries `text` (the server only needs `%PDF-`). */
export function pdfFile(name: string, text = randomBytes(6).toString('hex')): TestFile {
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Contents 4 0 R /Resources << >> >>',
    `<< /Length ${`BT (${text}) Tj ET`.length} >>\nstream\nBT (${text}) Tj ET\nendstream`,
  ];
  let body = '%PDF-1.4\n';
  const offsets: number[] = [];
  objects.forEach((o, i) => {
    offsets.push(body.length);
    body += `${i + 1} 0 obj\n${o}\nendobj\n`;
  });
  const xref = body.length;
  body += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`;
  for (const off of offsets) body += `${String(off).padStart(10, '0')} 00000 n \n`;
  body += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return { name, mimeType: PDF_TYPE, buffer: Buffer.from(body, 'latin1') };
}

export function txtFile(
  name: string,
  text = `E2E text ${randomBytes(8).toString('hex')}\n`,
): TestFile {
  return { name, mimeType: 'text/plain', buffer: Buffer.from(text, 'utf8') };
}

interface ZipEntry {
  name: string;
  data: Buffer;
  /** Override the uncompressed size written to the headers (a "zip bomb" declaration without the bytes). */
  declaredSize?: number;
}

/** Minimal zip writer (deflate, no zip64, no extra fields): enough for a Word package. */
function zip(entries: ZipEntry[]): Buffer {
  const locals: Buffer[] = [];
  const centrals: Buffer[] = [];
  let offset = 0;
  for (const entry of entries) {
    const name = Buffer.from(entry.name, 'utf8');
    const packed = deflateRawSync(entry.data);
    const size = entry.declaredSize ?? entry.data.length;
    const crc = crc32(entry.data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4); // version needed
    local.writeUInt16LE(0x0800, 6); // UTF-8 names
    local.writeUInt16LE(8, 8); // deflate
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(packed.length, 18);
    local.writeUInt32LE(size, 22);
    local.writeUInt16LE(name.length, 26);
    locals.push(local, name, packed);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    central.writeUInt16LE(20, 6);
    central.writeUInt16LE(0x0800, 8);
    central.writeUInt16LE(8, 10);
    central.writeUInt32LE(crc, 16);
    central.writeUInt32LE(packed.length, 20);
    central.writeUInt32LE(size, 24);
    central.writeUInt16LE(name.length, 28);
    central.writeUInt32LE(offset, 42);
    centrals.push(central, name);
    offset += local.length + name.length + packed.length;
  }
  const directory = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

/** A minimal Word package (`[Content_Types].xml`, `_rels/.rels`, `word/document.xml`) with `text` in the body. */
export function docxFile(
  name: string,
  text = randomBytes(6).toString('hex'),
  options: { declaredDocumentSize?: number } = {},
): TestFile {
  const contentTypes =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>' +
    '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">' +
    '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>' +
    '<Default Extension="xml" ContentType="application/xml"/>' +
    '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>' +
    '</Types>';
  const rels =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>' +
    '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">' +
    '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>' +
    '</Relationships>';
  const document =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>' +
    '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>' +
    `<w:p><w:r><w:t>${text}</w:t></w:r></w:p></w:body></w:document>`;
  return {
    name,
    mimeType: DOCX_TYPE,
    buffer: zip([
      { name: '[Content_Types].xml', data: Buffer.from(contentTypes) },
      { name: '_rels/.rels', data: Buffer.from(rels) },
      {
        name: 'word/document.xml',
        data: Buffer.from(document),
        declaredSize: options.declaredDocumentSize,
      },
    ]),
  };
}

/** A Windows executable header renamed to `name` (declared with the content type of the extension). */
export function executableAs(name: string, mimeType = PDF_TYPE): TestFile {
  const header = Buffer.alloc(512);
  header.write('MZ', 0, 'latin1');
  header.write('This program cannot be run in DOS mode.', 64, 'latin1');
  randomBytes(16).copy(header, 256);
  return { name, mimeType, buffer: header };
}

/** Valid UTF-8 text of exactly `bytes` bytes (spaces plus a unique first line). */
export function textOfSize(name: string, bytes: number): TestFile {
  const head = `size ${randomBytes(6).toString('hex')}\n`;
  return {
    name,
    mimeType: 'text/plain',
    buffer: Buffer.concat([Buffer.from(head), Buffer.alloc(bytes - head.length, 0x20)]),
  };
}

export function emptyFile(name: string): TestFile {
  return { name, mimeType: 'text/plain', buffer: Buffer.alloc(0) };
}

/** Same formatting as the app's file size pipe (Intl units), so a test asserts what the user reads. */
export function formatSize(bytes: number, lang: string): string {
  const [value, unit] =
    bytes < 1024
      ? [bytes, 'byte']
      : bytes < MB
        ? [bytes / 1024, 'kilobyte']
        : [bytes / MB, 'megabyte'];
  return new Intl.NumberFormat(lang, {
    style: 'unit',
    unit,
    unitDisplay: 'short',
    maximumFractionDigits: unit === 'byte' ? 0 : 1,
  }).format(value);
}
