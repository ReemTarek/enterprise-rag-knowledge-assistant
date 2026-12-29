// Renders the PDF documents of the golden corpus from Golden/source/** with headless Microsoft Edge.
// Usage: node make-pdfs.mjs <fontDir>   (fontDir holds NotoSans-Regular.ttf and Almarai-Regular.ttf, both SIL OFL 1.1)
// The PDFs embed only subsets of those two fonts (see FONT-LICENSE.md next to arabic-sample.pdf in the extraction fixtures).
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const golden = path.resolve(here, '..');
const fontDir = path.resolve(process.argv[2] ?? '');
const edge = process.env.EDGE_PATH ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const manifest = JSON.parse(readFileSync(path.join(golden, 'manifest.json'), 'utf8'));
const escape = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

for (const doc of manifest.filter((d) => d.format === 'pdf')) {
  const rtl = doc.language === 'ar';
  const source = readFileSync(path.join(golden, 'source', doc.knowledgeBase === 'B' ? 'kb-b' : doc.language, `${doc.name}.txt`), 'utf8');
  const pages = source.replace(/\r\n/g, '\n').split(/^---page---$/m);
  const body = pages.map((page, i) => {
    const blocks = page.trim().split(/\n\n+/).map((b) => (b.startsWith('# ')
      ? `<h2>${escape(b.slice(2))}</h2>` : `<p>${escape(b)}</p>`)).join('\n');
    return `<section${i > 0 ? ' style="break-before:page"' : ''}>${blocks}</section>`;
  }).join('\n');
  const tmp = mkdtempSync(path.join(os.tmpdir(), 'golden-pdf-'));
  for (const f of ['NotoSans-Regular.ttf', 'Almarai-Regular.ttf']) copyFileSync(path.join(fontDir, f), path.join(tmp, f));
  const html = `<!DOCTYPE html><html lang="${doc.language}" dir="${rtl ? 'rtl' : 'ltr'}"><head><meta charset="utf-8"><style>
@font-face{font-family:NotoLatin;src:url(NotoSans-Regular.ttf)}@font-face{font-family:ArFont;src:url(Almarai-Regular.ttf)}
body{font-family:NotoLatin,ArFont;font-size:15px;line-height:1.6}h2{font-size:19px;font-weight:normal}@page{margin:22mm}</style></head><body>${body}</body></html>`;
  writeFileSync(path.join(tmp, 'page.html'), html);
  const out = path.join(golden, 'corpus', doc.knowledgeBase === 'B' ? 'kb-b' : doc.language, `${doc.name}.pdf`);
  mkdirSync(path.dirname(out), { recursive: true });
  const profile = path.join(tmp, 'profile');
  const run = spawnSync(edge, ['--headless=new', '--disable-gpu', '--no-pdf-header-footer', `--user-data-dir=${profile}`, `--print-to-pdf=${out}`, path.join(tmp, 'page.html')], { stdio: 'inherit' });
  if (run.status !== 0) throw new Error(`Edge failed for ${doc.name}`);
  console.log('wrote', out);
}
