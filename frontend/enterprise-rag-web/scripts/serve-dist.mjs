// Serves the PRODUCTION build (dist/enterprise-rag-web/browser) like the Phase 11 reverse proxy will: static files,
// SPA fallback to index.html, and `/api` + `/health` forwarded to the API on the same origin. Used only by the
// Playwright project `chromium-prod` (strict-CSP spec); it adds NO security headers on purpose (the spec applies the
// CSP itself so that it tests the build, not this server). No dependencies.
// Usage: node scripts/serve-dist.mjs   (env: E2E_PROD_PORT=4300, E2E_API_URL=http://127.0.0.1:5180)
import { createReadStream, existsSync, statSync } from 'node:fs';
import http from 'node:http';
import { extname, join, normalize, resolve, sep } from 'node:path';

const root = resolve(process.argv[2] ?? 'dist/enterprise-rag-web/browser');
const port = Number(process.env.E2E_PROD_PORT || 4300);
const api = new URL(process.env.E2E_API_URL || 'http://127.0.0.1:5180');

if (!existsSync(join(root, 'index.html'))) {
  console.error(`serve-dist: ${join(root, 'index.html')} not found (run "npm run build" first).`);
  process.exit(1);
}

const types = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.woff2': 'font/woff2',
  '.ico': 'image/x-icon',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.txt': 'text/plain; charset=utf-8',
};

const isProxied = (path) =>
  path === '/health' || path.startsWith('/health/') || path === '/api' || path.startsWith('/api/');

function proxy(req, res) {
  const upstream = http.request(
    {
      hostname: api.hostname,
      port: api.port,
      method: req.method,
      path: req.url,
      headers: req.headers,
    },
    (up) => {
      res.writeHead(up.statusCode ?? 502, up.headers);
      up.pipe(res);
    },
  );
  upstream.on('error', () => {
    if (!res.headersSent) res.writeHead(502, { 'content-type': 'text/plain' });
    res.end('Bad gateway');
  });
  req.pipe(upstream);
}

function serveFile(res, file, method) {
  res.writeHead(200, {
    'content-type': types[extname(file)] ?? 'application/octet-stream',
    // Hashed assets never change; index.html must always be revalidated.
    'cache-control': file.endsWith('index.html')
      ? 'no-cache'
      : 'public, max-age=31536000, immutable',
  });
  if (method === 'HEAD') res.end();
  else createReadStream(file).pipe(res);
}

http
  .createServer((req, res) => {
    const { pathname } = new URL(req.url ?? '/', 'http://localhost');
    if (isProxied(pathname)) return proxy(req, res);
    if (req.method !== 'GET' && req.method !== 'HEAD') {
      res.writeHead(405).end();
      return;
    }
    let decoded;
    try {
      decoded = decodeURIComponent(pathname);
    } catch {
      res.writeHead(400).end();
      return;
    }
    const file = normalize(join(root, decoded));
    if (file !== root && !file.startsWith(root + sep)) {
      res.writeHead(403).end();
      return;
    }
    if (existsSync(file) && statSync(file).isFile()) return serveFile(res, file, req.method);
    // A missing file with an extension is a 404 (never answer a font/script request with HTML); routes fall back.
    if (extname(decoded)) {
      res.writeHead(404).end();
      return;
    }
    serveFile(res, join(root, 'index.html'), req.method);
  })
  .listen(port, '127.0.0.1', () => console.log(`serve-dist: ${root} on http://localhost:${port}`));
