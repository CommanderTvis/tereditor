import assert from 'node:assert/strict';
import { once } from 'node:events';
import fs from 'node:fs/promises';
import { createReadStream } from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { cacheDir } from '../../scripts/cache-dir.mjs';

// A key saved in Settings › Plugins › Model providers reaches the Pi inside a Playground tab, from the real page: the Providers
// plugin stores it on the tab's disk, the Pi plugin's launch hands the in-page agent where to read it, and the agent sends it to
// its provider only. Every request that would leave the page is recorded and refused, so no key reaches a real provider.
// The key stays out of addresses, request bodies, the console and web storage; the tab's IndexedDB holds it only in the key
// store's own file (the Playground keeps keys in the browser's storage), and not once the key is removed.
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
process.env.PLAYWRIGHT_BROWSERS_PATH ??= cacheDir('playwright');
const { chromium } = await import('../../src/Tereditor.Browser/node_modules/playwright/index.mjs');
const bundle = path.join(root, 'src/Tereditor.Browser/bin/Release/net11.0-browser/publish/wwwroot');
const types = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.json': 'application/json', '.wasm': 'application/wasm', '.css': 'text/css', '.svg': 'image/svg+xml', '.ttf': 'font/ttf', '.woff2': 'font/woff2' };
const server = http.createServer(async (request, response) => {
  response.setHeader('Cross-Origin-Opener-Policy', 'same-origin');
  response.setHeader('Cross-Origin-Embedder-Policy', 'require-corp');
  try {
    const pathname = new URL(request.url, 'http://localhost').pathname;
    const file = path.resolve(bundle, '.' + (pathname === '/' ? '/index.html' : pathname));
    if (!file.startsWith(bundle + path.sep)) throw new Error('Outside bundle');
    if (!(await fs.stat(file)).isFile()) throw new Error('Not a file');
    response.setHeader('Content-Type', types[path.extname(file)] ?? 'application/octet-stream');
    createReadStream(file).on('error', () => response.destroy()).pipe(response);
  } catch { response.writeHead(404).end(); }
});
server.listen(0, '127.0.0.1'); await once(server, 'listening');
const origin = `http://127.0.0.1:${server.address().port}`;

async function until(read, accept, message, ms = 60000) {
  const deadline = Date.now() + ms;
  let value;
  while (Date.now() < deadline) {
    value = await read();
    if (accept(value)) return value;
    await new Promise(resolve => setTimeout(resolve, 200));
  }
  throw new Error(message + (value === undefined ? '' : `: ${typeof value === 'string' ? value.slice(-600) : JSON.stringify(value).slice(-600)}`));
}

const KEY = 'sk-ant-browser-check-91d2c7';
const OTHER = 'sk-proj-browser-check-5b0e';
let browser;
try {
  browser = await chromium.launch({ channel: process.env.TEREDITOR_BROWSER_CHANNEL ?? 'chromium', headless: true });
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
  const console_ = [];
  page.on('console', message => console_.push(message.text()));
  const outside = [];
  await page.route(url => url.origin !== origin, async route => {
    const request = route.request();
    outside.push({ url: request.url(), headers: JSON.stringify(await request.allHeaders()), body: request.postData() ?? '' });
    await route.abort('blockedbyclient');
  });
  await page.goto(origin);
  await page.waitForFunction(() => typeof getDotnetRuntime === 'function' && !!getDotnetRuntime(0)?.getAssemblyExports);
  await page.waitForFunction(() => document.querySelector('.tereditor-window canvas')?.width > 100);
  await page.evaluate(async () => { const exports = await getDotnetRuntime(0).getAssemblyExports('Tereditor.UI.dll'); globalThis.check = exports.Tereditor.Browser.Checks.BrowserChecks; });
  const status = () => page.evaluate(async () => JSON.parse(await check.ConnectStatus()));
  const snapshot = () => page.evaluate(async () => JSON.parse(await check.Snapshot()));
  for (let attempt = 0; attempt < 10 && (await snapshot()).length === 0; attempt++) {
    const { Playground } = await until(status, value => value?.Playground, 'The Connect screen has no Open Playground button');
    await page.mouse.click(Playground.X + 40, Playground.Y + 20);
    for (const end = Date.now() + 6000; Date.now() < end && (await snapshot()).length === 0;) await new Promise(resolve => setTimeout(resolve, 200));
  }
  await until(snapshot, value => value.length > 0 && ['pi', 'providers'].every(id => value[0].Plugins.includes(id)), 'The Playground did not start Pi and Model providers');
  console.log('PASS the Playground runs Pi and Model providers');

  const home = await page.evaluate(() => check.TabHome());
  const keyFile = `${home}/.tereditor/providers/keys/anthropic`;
  // Sends a message; a refused prompt comes back as the send's error, which this returns (null when Pi took it).
  const chat = (id, text) => page.evaluate(([id, text]) => check.PiSay(id, text), [id, text]).then(() => null, error => error.message);
  const toAnthropic = () => outside.filter(request => new URL(request.url).host === 'api.anthropic.com');
  const stored = () => page.evaluate(() => new Promise((resolve, reject) => {
    const open = indexedDB.open('tereditor-tabhost', 1);
    open.onerror = () => reject(open.error);
    open.onsuccess = () => {
      const rows = [];
      const cursor = open.result.transaction('entries').objectStore('entries').openCursor();
      cursor.onsuccess = () => {
        const at = cursor.result;
        if (!at) { open.result.close(); return resolve(rows); }
        if (at.value?.data) rows.push([at.key, new TextDecoder().decode(at.value.data)]);
        at.continue();
      };
    };
  }));
  const holding = async secret => (await stored()).filter(([, text]) => text.includes(secret)).map(([file]) => file);

  // A chat with no key sends nothing and says what to do.
  assert.match(await chat('keys-1', 'hello') ?? '', /No model is available\. Add an API key in Settings/, 'A chat with no key did not say so.');
  assert.equal(toAnthropic().length, 0);
  console.log('PASS with no saved key the tab\'s Pi sends nothing and says so');

  // A key saved in Settings reaches the provider from an open chat, as the key and nowhere else in the request.
  await page.evaluate(([id, key]) => check.SaveModelKey(id, key), ['anthropic', KEY]);
  assert(await page.evaluate(file => check.TabFileExists(file), keyFile), `The key store has no ${keyFile}.`);
  assert.equal(await chat('keys-1', 'hello again'), null);
  const sent = await until(toAnthropic, requests => requests.some(request => request.url.includes('/v1/messages')), 'The saved key never reached the provider');
  assert(sent.every(request => request.headers.includes(KEY) && !request.url.includes(KEY) && !request.body.includes(KEY)), 'The key travelled outside its header.');
  console.log(`PASS a key saved in Model providers reaches its provider (${sent.length} requests, the key only in a header)`);
  await page.evaluate(() => check.SaveTabDisk());
  assert.deepEqual(await holding(KEY), [keyFile], 'The key is kept in the browser\'s storage only as the key store\'s file.');
  console.log('PASS the browser keeps the key only as the key store\'s own file');

  // A model source chosen for Pi leaves only its provider: a key of another provider is not used.
  await page.evaluate(([id, key]) => check.SaveModelKey(id, key), ['openai', OTHER]);
  await page.evaluate(() => check.SetModelSource('pi', 'openai'));
  const before = outside.length;
  assert.equal(await chat('keys-2', 'hello'), null);
  const chosen = await until(() => outside.slice(before), requests => requests.some(request => new URL(request.url).host === 'api.openai.com'), 'A chosen model source was not used');
  assert(!chosen.some(request => request.headers.includes(KEY) || new URL(request.url).host === 'api.anthropic.com'), 'A key outside the model source was sent.');
  await page.evaluate(() => check.SetModelSource('pi', null));
  await page.evaluate(id => check.RemoveModelKey(id), 'openai');
  console.log('PASS a chosen model source is the only provider the tab\'s Pi uses');

  // A removed key is gone from the tab: the chat stops sending, and the browser's storage no longer holds it.
  await page.evaluate(id => check.RemoveModelKey(id), 'anthropic');
  assert(!(await page.evaluate(file => check.TabFileExists(file), keyFile)), 'The removed key is still on the tab\'s disk.');
  const after = toAnthropic().length;
  assert.match(await chat('keys-1', 'one more') ?? '', /The key for this model was removed|No model is available/, 'A chat whose key was removed did not say so.');
  assert.equal(toAnthropic().length, after, 'A removed key was used.');
  await page.evaluate(() => check.SaveTabDisk());
  assert.deepEqual(await holding(KEY), [], 'The removed key is still in the browser\'s storage.');
  assert.deepEqual(await holding(OTHER), [], 'A removed key is still in the browser\'s storage.');
  console.log('PASS a removed key leaves the tab\'s disk and the browser\'s storage, and is not sent again');

  const web = await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }));
  for (const secret of [KEY, OTHER]) {
    assert(!web.includes(secret), 'A key is in local or session storage.');
    assert(!console_.some(line => line.includes(secret)), 'A key is in the console.');
    assert(!outside.some(request => request.url.includes(secret) || request.body.includes(secret)), 'A key is in an address or a request body.');
  }
  console.log('PASS no key in web storage, the console, an address or a request body');
} finally {
  await browser?.close();
  await new Promise(resolve => server.close(resolve));
}
