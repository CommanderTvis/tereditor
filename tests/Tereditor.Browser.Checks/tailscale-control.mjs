// Headless Chromium checks of the control server probe in tailscale.js (Headscale, experimental, untested): a fake control
// server on another origin answers GET /key with or without Access-Control-Allow-Origin, and a page served from the
// page origin runs the real probe. Only loopback servers are involved; nothing leaves this machine.
import assert from 'node:assert/strict';
import { once } from 'node:events';
import fs from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { cacheDir } from '../../scripts/cache-dir.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
process.env.PLAYWRIGHT_BROWSERS_PATH ??= cacheDir('playwright');
const { chromium } = await import('../../src/Tereditor.Browser/node_modules/playwright/index.mjs');
const script = await fs.readFile(path.join(root, 'src/Tereditor.Browser/wwwroot/tailscale.js'), 'utf8');

const pageServer = http.createServer((request, response) => {
  if (request.url === '/tailscale.js') response.writeHead(200, { 'Content-Type': 'text/javascript' }).end(script);
  else response.writeHead(200, { 'Content-Type': 'text/html' }).end('<!doctype html><title>page</title>');
});
pageServer.listen(0, '127.0.0.1'); await once(pageServer, 'listening');
const pageOrigin = `http://127.0.0.1:${pageServer.address().port}`;

// One fake control server: its behavior is chosen by the first path segment's mode, kept per server.
const requests = [];
function fakeControl(mode) {
  const server = http.createServer((request, response) => {
    requests.push({ mode, method: request.method, url: request.url, origin: request.headers.origin });
    if (mode === 'hang') return;
    const headers = { 'Content-Type': 'application/json' };
    if (mode === 'allowed' || mode === 'status') headers['Access-Control-Allow-Origin'] = pageOrigin;
    if (mode === 'wrong-origin') headers['Access-Control-Allow-Origin'] = 'https://elsewhere.example';
    response.writeHead(mode === 'status' ? 400 : 200, headers).end('{}');
  });
  server.listen(0, '127.0.0.1');
  return once(server, 'listening').then(() => ({ server, url: `http://127.0.0.1:${server.address().port}` }));
}
const blocked = await fakeControl('blocked');
const wrong = await fakeControl('wrong-origin');
const allowed = await fakeControl('allowed');
const status = await fakeControl('status');
const hang = await fakeControl('hang');
const closed = await fakeControl('closed');
closed.server.close(); await once(closed.server, 'close');

let browser;
const watchdog = setTimeout(() => { console.error('tailscale-control.mjs exceeded two minutes'); process.exit(1); }, 120000);
try {
  browser = await chromium.launch({ channel: process.env.TEREDITOR_BROWSER_CHANNEL ?? 'chromium', headless: true });
  const page = await browser.newPage();
  await page.goto(pageOrigin + '/');
  await page.evaluate(async () => { globalThis.ts = await import('/tailscale.js'); });
  const probe = (url, timeoutMs = 5000) => page.evaluate(([controlURL, timeoutMs]) => globalThis.ts.probeControlIn({ fetch: globalThis.fetch.bind(globalThis), controlURL, timeoutMs }), [url, timeoutMs]);

  assert.equal(await probe(blocked.url), false, 'A server that sends no Access-Control-Allow-Origin on /key is reported as not reachable.');
  assert.equal(requests.at(-1).url, '/key?v=0', 'The check asks for /key, the first request the node makes.');
  assert.equal(requests.at(-1).method, 'GET', 'The check is a plain GET.');
  assert.equal(requests.at(-1).origin, pageOrigin, 'The server sees the page origin, as it does from the node.');
  assert.equal(await probe(wrong.url), false, 'A server that allows another origin is reported as not reachable.');
  assert.equal(await probe(closed.url), false, 'A server nobody listens on is reported as not reachable, in the same words.');
  assert.equal(await probe(allowed.url), true, 'A server that allows the page is reachable.');
  assert.equal(await probe(status.url), true, 'A readable error answer still means the page may talk to the server.');
  const hung = Date.now();
  assert.equal(await probe(hang.url, 600), false, 'A server that never answers is bounded by the timeout.');
  assert.ok(Date.now() - hung < 5000, 'The timeout ends the check quickly.');

  // Cancel: the page's own probe stops at once and the request is aborted.
  const canceled = await page.evaluate(async url => {
    const pending = globalThis.ts.probeControl(url).then(() => 'answered', error => error?.name ?? 'rejected');
    await new Promise(resolve => setTimeout(resolve, 100));
    globalThis.ts.cancelProbe();
    return pending;
  }, hang.url);
  assert.equal(canceled, 'AbortError', 'Cancel stops the check without a verdict.');

  // Outside traffic: only the fake servers the checks entered were contacted.
  assert.ok(requests.every(request => ['blocked', 'wrong-origin', 'allowed', 'status', 'hang'].includes(request.mode)), 'Only the entered servers get a request.');
  console.log('PASS tailscale-control.mjs: blocked, wrong origin, unreachable, allowed, readable error, timeout and cancel in headless Chromium');
} finally {
  clearTimeout(watchdog);
  await browser?.close();
  for (const s of [pageServer, blocked.server, wrong.server, allowed.server, status.server, hang.server]) { s.closeAllConnections?.(); s.close(); }
}
