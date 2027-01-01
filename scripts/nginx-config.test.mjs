// The deployed SPA proxy must never give up on /api/ before the API does: a slow answer would otherwise become an nginx 504
// (HTML, not the API problem format) while the API is still working. The API's worst case is read from its own defaults.
// Run: node --test scripts/nginx-config.test.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const template = readFileSync(path.join(repoRoot, 'frontend/enterprise-rag-web/nginx/default.conf.template'), 'utf8');
const options = readFileSync(path.join(repoRoot, 'src/EnterpriseRag.Shared/Options/OllamaOptions.cs'), 'utf8');
const apiSettings = JSON.parse(readFileSync(path.join(repoRoot, 'src/EnterpriseRag.API/appsettings.json'), 'utf8'));

const optionDefault = (name) => {
  const match = new RegExp(`public int ${name} \\{ get; set; \\} = (\\d+);`).exec(options);
  assert.ok(match, `${name} default not found in OllamaOptions.cs`);
  return Number(match[1]);
};

const locationBlock = (header) => {
  const start = template.indexOf(header);
  assert.ok(start >= 0, `${header} block not found`);
  return template.slice(start, template.indexOf('\n    }', start));
};

const seconds = (block, directive) => {
  const match = new RegExp(`${directive}\\s+(\\d+)s;`).exec(block);
  assert.ok(match, `${directive} not set in block`);
  return Number(match[1]);
};

/** Worst case of one answer request: wait for a chat slot + query embedding (1 + retries attempts) + one chat call. */
const apiWorstCaseSeconds = () => {
  const chatTimeout = apiSettings.Ai?.Ollama?.TimeoutSeconds ?? optionDefault('TimeoutSeconds');
  const queue = optionDefault('QueueWaitSeconds');
  const embedding = optionDefault('QueryTimeoutSeconds') * (1 + optionDefault('QueryMaxRetries'));
  return queue + embedding + chatTimeout;
};

test('the /api/ proxy timeouts exceed the API worst case for one answer (queue wait + query embedding + chat)', () => {
  const api = locationBlock('location ^~ /api/ {');
  const worst = apiWorstCaseSeconds();
  assert.ok(worst >= 300, `sanity: the worst case should be read from the options (got ${worst})`);
  assert.ok(seconds(api, 'proxy_read_timeout') > worst, `proxy_read_timeout must exceed ${worst} s`);
  assert.ok(seconds(api, 'proxy_send_timeout') > worst, `proxy_send_timeout must exceed ${worst} s`);
});

test('the /api/ proxy timeout stays bounded (a stuck upstream must not hold a connection for ever)', () => {
  const api = locationBlock('location ^~ /api/ {');
  assert.ok(seconds(api, 'proxy_read_timeout') <= 900);
});

test('the worst-case model assumes exactly one chat attempt: the chat adapter must not retry', () => {
  const chat = readFileSync(path.join(repoRoot, 'src/EnterpriseRag.Infrastructure/Ai/OllamaChatCompletionService.cs'), 'utf8');
  assert.match(chat, /PostAsync<OllamaChatRequest, OllamaChatResponse>\([^;]*maxAttempts:\s*1/s, 'chat must be sent with maxAttempts: 1');
});

/** Text of one method: from its signature to the matching closing brace. */
const methodText = (source, signature) => {
  const start = source.indexOf(signature);
  assert.ok(start >= 0, `${signature} not found`);
  const open = source.indexOf('{', start);
  let depth = 0;
  for (let i = open; i < source.length; i++) {
    if (source[i] === '{') depth++;
    if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
  }
  assert.fail(`${signature} has no closing brace`);
};

test('the streaming chat call is sent once: OllamaHttpClient.OpenStreamAsync has no retry loop', () => {
  const client = readFileSync(path.join(repoRoot, 'src/EnterpriseRag.Infrastructure/Ai/OllamaHttpClient.cs'), 'utf8');
  const method = methodText(client, 'public async Task<Stream> OpenStreamAsync<TRequest>(');
  assert.doesNotMatch(method, /attempt/i, 'the streaming call must not loop or count attempts');
  assert.doesNotMatch(method, /\b(for|while)\s*\(/, 'the streaming call must not loop');
  assert.match(method, /HttpCompletionOption\.ResponseHeadersRead/);
});

test('the stream adapter opens the HTTP call exactly once and neither retries nor catches to reopen', () => {
  const stream = readFileSync(path.join(repoRoot, 'src/EnterpriseRag.Infrastructure/Ai/OllamaChatStream.cs'), 'utf8');
  const code = stream.replace(/\/\/\/?.*$/gm, ''); // comments may say "retry"
  assert.equal(code.match(/\.OpenStreamAsync\s*[<(]/g)?.length, 1, 'OllamaChatStream must open the HTTP call in exactly one place');
  assert.doesNotMatch(code, /retry|attempt|polly|goto\s/i, 'no retry or re-open logic in the stream adapter');
  const service = readFileSync(path.join(repoRoot, 'src/EnterpriseRag.Infrastructure/Ai/OllamaChatCompletionService.cs'), 'utf8');
  assert.doesNotMatch(service.replace(/\/\/\/?.*$/gm, ''), /OpenStreamAsync<[^;]*maxAttempts/s, 'the streaming open takes no attempt count');
});

test('the idle timeout is shorter than TimeoutSeconds, the value the worst case already uses', () => {
  assert.ok(optionDefault('ChatIdleTimeoutSeconds') < optionDefault('TimeoutSeconds'));
});
