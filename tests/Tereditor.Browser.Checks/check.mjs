import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { once } from 'node:events';
import fs from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { cacheDir } from '../../scripts/cache-dir.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
process.env.PLAYWRIGHT_BROWSERS_PATH ??= cacheDir('playwright');
const { chromium } = await import('../../src/Tereditor.Browser/node_modules/playwright/index.mjs');
const scratch = path.join(root, '.bench/browser-checks');
const fixture = path.join(scratch, 'fixture');
const token = randomUUID();
let host, browser;

async function port() {
  const server = net.createServer();
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const value = server.address().port; await new Promise(resolve => server.close(resolve));
  return value;
}
async function until(read, accept, message) {
  const deadline = Date.now() + 30000;
  while (Date.now() < deadline) {
    const value = await read();
    if (accept(value)) return value;
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error(message);
}
function pdfFixture(rotation = 0, crop = '', unicode = false) {
  const content = `BT /F1 18 Tf 20 60 Td (${unicode ? 'AB' : 'Browser PDF fixture'}) Tj ET`;
  const objects = ['<< /Type /Catalog /Pages 2 0 R >>', '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    `<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 120] /Rotate ${rotation} ${crop && `/CropBox [${crop}]`} /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>`,
    `<< /Length ${content.length} >>\nstream\n${content}\nendstream`,
    `<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica ${unicode ? '/ToUnicode 6 0 R' : ''} >>`];
  if (unicode) {
    const map = '/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n/CMapName /Fixture def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n2 beginbfchar\n<41> <D83DDE80>\n<42> <00E9>\nendbfchar\nendcmap\nCMapName currentdict /CMap defineresource pop\nend\nend';
    objects.push(`<< /Length ${map.length} >>\nstream\n${map}\nendstream`);
  }
  let pdf = '%PDF-1.4\n'; const offsets = [];
  objects.forEach((object, index) => { offsets.push(pdf.length); pdf += `${index + 1} 0 obj\n${object}\nendobj\n`; });
  const xref = pdf.length;
  pdf += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map(offset => `${String(offset).padStart(10, '0')} 00000 n \n`).join('')}trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(pdf, 'latin1');
}

try {
  await fs.mkdir(fixture, { recursive: true });
  // Borrow existing Git objects and materialize one file: no fixture commit or signing bypass.
  execFileSync('git', ['init', '-q', '-b', 'main', fixture]);
  const common = execFileSync('git', ['rev-parse', '--path-format=absolute', '--git-common-dir'], { cwd: root, encoding: 'utf8' }).trim();
  await fs.mkdir(path.join(fixture, '.git/objects/info'), { recursive: true });
  await fs.writeFile(path.join(fixture, '.git/objects/info/alternates'), path.join(common, 'objects') + '\n');
  execFileSync('git', ['update-ref', 'refs/heads/main', execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim()], { cwd: fixture });
  execFileSync('git', ['sparse-checkout', 'set', '--no-cone', '/README.md'], { cwd: fixture });
  execFileSync('git', ['checkout', '-q', 'main'], { cwd: fixture });
  await fs.writeFile(path.join(fixture, 'hello.txt'), 'Browser editor fixture\n');
  await fs.writeFile(path.join(fixture, 'diagram.md'), '# Browser\n\n```mermaid\nflowchart LR\nA[Browser] --> B[Host]\n```\n');
  await fs.writeFile(path.join(fixture, 'sample.pdf'), pdfFixture());
  if (process.env.TEREDITOR_BROWSER_BUNDLE) {
    const prose = '# Plain prose benchmark\n\n' + Array.from({ length: 1024 }, (_, index) => 'Paragraph ' + index + '. ' + Array(5).fill('A readable paragraph explains the behavior of a workspace, its files, and the controls used to navigate between documents.').join(' ')).join('\n\n');
    await fs.writeFile(path.join(fixture, 'prose.md'), prose.replace('\n\n', '\n\n' + String.fromCharCode(96).repeat(3) + 'mermaid\nflowchart LR\nA[AotDiagram] --> B[Browser]\n' + String.fromCharCode(96).repeat(3) + '\n\n'));
  }
  // An external plugin is discovered and listed, but refused when enabled: no external code runs in the host or the app.
  const outsider = path.join(scratch, 'state/plugins/outsider');
  await fs.mkdir(path.join(outsider, 'assets'), { recursive: true });
  await fs.writeFile(path.join(outsider, 'tereditor-plugin.json'), JSON.stringify({ id: 'outsider', label: 'Outsider', icon: 'puzzle-2-line', version: '1.0.0', apiGeneration: 2, wireVersion: 1, host: 'outsider.Host.dll', ui: 'outsider.UI.dll', assets: 'assets' }));
  await fs.writeFile(path.join(outsider, 'assets/icon.svg'), '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"/>');
  const browserPort = await port();
  const address = `http://127.0.0.1:${browserPort}`;
  host = spawn(process.env.DOTNET ?? 'dotnet', ['src/Tereditor.Host.Remote/bin/Release/net11.0/Tereditor.Host.Remote.dll'], {
    cwd: root, stdio: ['ignore', 'ignore', 'pipe'], env: { ...process.env, TEREDITOR_ROOT: fixture, TEREDITOR_STATE_DIR: path.join(scratch, 'state'),
      TEREDITOR_TOKEN: token, TEREDITOR_PORT: String(browserPort),
      TEREDITOR_BROWSER_ROOT: process.env.TEREDITOR_BROWSER_BUNDLE ?? path.join(root, 'src/Tereditor.Browser/bin/Release/net11.0-browser/publish/wwwroot'), Logging__LogLevel__Default: 'Warning' }
  });
  let hostError = ''; host.stderr.on('data', data => { hostError += data; });
  await until(async () => { try { return await fetch(address); } catch { if (host.exitCode !== null) throw new Error(hostError); } }, response => response?.ok, 'Browser host did not start.');
  browser = await chromium.launch({ channel: 'chromium', headless: true });
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
  let brotliRuntime = false;
  page.on('response', response => {
    if (response.url().includes('/_framework/') && response.url().endsWith('.wasm') && response.headers()['content-encoding'] === 'br') brotliRuntime = true;
  });
  let publishedPluginRequest = false, graphReplyStarted = false, publishedPluginReply = false, proseDeliveredAt;
  page.on('websocket', socket => {
    socket.on('framesent', ({ payload }) => {
      const text = Buffer.from(payload).toString('utf8');
      if (text.includes('branch-graph') && text.includes('projectId')) publishedPluginRequest = true;
    });
    socket.on('framereceived', ({ payload }) => {
      const text = Buffer.from(payload).toString('utf8');
      if (text.includes('# Plain prose benchmark')) proseDeliveredAt ??= performance.now();
      // A long history's reply spans several frames: its first one opens the list and its last one closes the record.
      if (text.includes('\"commits\"')) graphReplyStarted = true;
      if (graphReplyStarted && text.includes('\"hasMore\"')) publishedPluginReply = true;
    });
  });
  // The shared Skia pixel/input suite exercises the actual loading fallback.
  // Default restty and its failure paths are covered by restty.mjs.
  if (!process.env.TEREDITOR_BROWSER_BUNDLE) await page.route('**/vendor/restty/**', route => route.abort());
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => { if (response.status() >= 400) console.error('HTTP ' + response.status() + ': ' + response.url()); });
  page.on('console', message => { if (message.type() === 'error') console.error(message.text().slice(0, 2000)); });
  const sockets = new Set(); let disconnected = false;
  await page.routeWebSocket('**/rpc', route => {
    if (disconnected) { route.close({ code: 1013, reason: 'Acceptance network interruption' }); return; }
    const server = route.connectToServer(); const connection = { route, server }; sockets.add(connection);
    route.onClose((code, reason) => { sockets.delete(connection); server.close({ code, reason }); });
    server.onClose((code, reason) => { sockets.delete(connection); route.close({ code, reason }); });
  });
  await page.addInitScript(({ address, token, fixture, deployment }) => {
    if (deployment) sessionStorage.setItem('tereditor:endpoint', JSON.stringify({ Address: address, Token: token }));
    if (deployment) {
      const tab = { Id: 'file:prose.md', Title: 'prose.md', Kind: 'file', Path: 'prose.md' };
      const layout = { Center: { GroupId: 'center' }, Groups: [
        { Id: 'center', Region: 'center' },
        { Id: 'projects', Region: 'left', Tools: [{ Id: 'projects', Title: 'Projects', Kind: 'tool' }] },
        { Id: 'graph', Region: 'right', Tools: [{ Id: 'plugin:branch-graph:graph', Title: 'Branch graph', Kind: 'tool' }] }
      ], ActiveWorkspace: fixture, Workspaces: { [fixture]: { Documents: { center: [tab] }, Selected: { center: tab.Id, graph: 'plugin:branch-graph:graph' }, FocusedCenter: 'center' } } };
      localStorage.setItem('tereditor:profile', JSON.stringify({ LastProject: fixture, Windows: [{ LastProject: fixture, Layout: layout }] }));
      const OriginalWorker = globalThis.Worker;
      globalThis.Worker = class extends OriginalWorker {
        constructor(...args) { super(...args); this.addEventListener('message', ({ data }) => {
          if (typeof data?.result === 'string' && data.result.includes('AotDiagram')) globalThis.publishedMermaid = true;
        }); }
      };
    } else {
    if (!localStorage.getItem('tereditor:profile')) localStorage.setItem('tereditor:profile', JSON.stringify({ LastProject: fixture, Windows: [{ LastProject: fixture }] }));
    }
  }, { address, token, fixture, deployment: !!process.env.TEREDITOR_BROWSER_BUNDLE });
  await page.goto(address);
  await page.waitForFunction(() => globalThis.getDotnetRuntime?.(0)?.getAssemblyExports);
  await page.waitForFunction(() => document.querySelector('.tereditor-window canvas')?.width > 100);
  console.log('Browser runtime loaded');
  if (process.env.TEREDITOR_BROWSER_BUNDLE) {
    assert.equal(await page.evaluate(async () => {
      const exports = await getDotnetRuntime(0).getAssemblyExports('Tereditor.UI.dll');
      return !!exports.tereditor?.Browser?.Checks;
    }), false, 'The deployment bundle must exclude acceptance hooks.');
    await page.waitForFunction(() => document.querySelector('.tereditor-workbench canvas'));
    assert.equal(await page.locator('#window-bar').count(), 0);
    assert.equal(await page.locator('.tereditor-workbench').evaluate(element => element.getBoundingClientRect().top), 0);
    assert.match(await page.evaluate(async () => (await import('./tereditor.js')).renderMermaid('flowchart LR\nA[Published] --> B[Host]', '{}')), /<svg.*Published/s);
    await until(() => Promise.resolve(publishedPluginRequest && publishedPluginReply), Boolean, 'The normal bundle did not mount a builtin plugin and complete its typed JSON request');
    await page.waitForFunction(() => globalThis.publishedMermaid === true);
    await until(async () => {
      const pixels = await page.screenshot({ clip: { x: 450, y: 400, width: 250, height: 300 } });
      return await page.evaluate(async data => {
        const image = new Image(); image.src = 'data:image/png;base64,' + data; await image.decode();
        const canvas = document.createElement('canvas'); canvas.width = image.width; canvas.height = image.height;
        const context = canvas.getContext('2d'); context.drawImage(image, 0, 0);
        const values = context.getImageData(0, 0, canvas.width, canvas.height).data;
        let textRows = 0;
        for (let y = 0; y < canvas.height; y++) {
          const edge = (y * canvas.width + canvas.width - 1) * 4; let ink = 0;
          for (let x = 0; x < canvas.width - 1; x++) {
            const offset = (y * canvas.width + x) * 4;
            if (Math.abs(values[offset] - values[edge]) + Math.abs(values[offset + 1] - values[edge + 1]) + Math.abs(values[offset + 2] - values[edge + 2]) > 180) ink++;
          }
          if (ink > 6) textRows++;
        }
        return textRows;
      }, pixels.toString('base64'));
    }, rows => rows > 80, 'The published restored prose preview did not paint its body text');
    assert.ok(proseDeliveredAt, 'The normal bundle must read the restored prose document');
    console.log('Published prose data-to-paint: ' + (performance.now() - proseDeliveredAt).toFixed(0) + ' ms');
    // The published bundle has no hooks to read its controls, so Settings is judged by what it covers.
    const middle = () => page.screenshot({ clip: { x: 400, y: 300, width: 400, height: 300 } });
    let settled;
    await page.mouse.move(700, 880);
    await until(async () => { settled = await middle(); await new Promise(resolve => setTimeout(resolve, 500)); return settled.equals(await middle()); }, Boolean, 'The published workbench did not come to rest.');
    await page.mouse.click(44, 24);
    await until(middle, shot => !shot.equals(settled), 'The header gear did not open Settings in the published bundle.');
    await page.keyboard.press('Escape');
    await page.mouse.move(700, 880);
    await until(middle, shot => shot.equals(settled), 'Escape did not close Settings in the published bundle.');
    assert.deepEqual(errors, []);
    assert.ok(brotliRuntime, 'The published runtime must load through negotiated Brotli compression.');
    console.log('PASS Brotli runtime, published browser prose/Mermaid/Settings, external managed plugin JSON, full viewport and excluded test hooks');
  } else {
  await page.evaluate(async () => { const exports = await getDotnetRuntime(0).getAssemblyExports('Tereditor.UI.dll'); globalThis.check = exports.Tereditor.Browser.Checks.BrowserChecks; });
  // A hook that never answers would hang the run without a word: report what the runtime still does instead.
  const answered = async (what, call) => {
    const late = Symbol(); let timer;
    const result = await Promise.race([call, new Promise(resolve => { timer = setTimeout(resolve, 60000, late); })]);
    clearTimeout(timer);
    if (result !== late) return result;
    const ask = name => Promise.race([page.evaluate(name => check[name](), name), new Promise(resolve => setTimeout(resolve, 8000, 'no answer'))]);
    const workers = await page.evaluate(() => { const pool = getDotnetRuntime(0).Module.PThread; return `${Object.keys(pool.pthreads).length} running, ${pool.unusedWorkers.length} unused`; });
    const open = await page.evaluate(() => [...document.querySelectorAll('.tereditor-window')].map(element => `${element.id} ${element.style.visibility}`).join(', '));
    throw new Error(`${what} did not answer. Dispatcher answers: ${await ask('DispatcherAnswers')}. Host calls pending: ${await ask('PendingCalls')}. Workers: ${workers}. Windows: ${open}.`);
  };
  const command = process.platform === 'darwin' ? 'Meta' : 'Control';
  const fields = async () => page.evaluate(async () => JSON.parse(await check.ConnectFields()));
  await page.waitForFunction(() => document.querySelector('.tereditor-window canvas')?.width > 100);
  await until(fields, fields => ['ConnectAddress', 'ConnectToken'].every(name => fields.find(field => field.Name === name)?.Position?.Y > 0), 'The connect form did not appear.');
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'], { origin: address });
  const clipboard = await page.evaluate(() => navigator.clipboard.readText());
  try {
    for (const [name, value] of [['ConnectAddress', address], ['ConnectToken', token]]) {
      await until(async () => {
        const field = (await fields()).find(field => field.Name === name);
        await page.mouse.click(field.Position.X + 20, field.Position.Y + 15);
        return (await fields()).find(field => field.Name === name);
      }, field => field.IsFocused, 'The connection field did not receive browser focus.');
      await page.keyboard.type('replace this');
      await page.keyboard.press(`${command}+a`);
      await until(fields, fields => { const field = fields.find(field => field.Name === name); return Math.abs(field.SelectionEnd - field.SelectionStart) === field.Text.length; }, 'Command+A did not select the field.');
      await page.evaluate(value => navigator.clipboard.writeText(value), value);
      await page.keyboard.press(`${command}+v`);
      await until(fields, fields => fields.find(field => field.Name === name)?.Text === value, 'Command+V did not paste into the field.');
    }
  } finally { await page.evaluate(value => navigator.clipboard.writeText(value), clipboard); }
  await page.keyboard.press('Enter');
  console.log('PASS native platform Select All and Paste shortcuts in browser connection fields');
  const snapshot = async () => {
    let timer;
    try { return await Promise.race([page.evaluate(async () => JSON.parse(await check.Snapshot())), new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Browser dispatcher stopped responding: ' + errors.join('; '))), 5000); })]); }
    finally { clearTimeout(timer); }
  };
  let windows = await until(snapshot, windows => windows[0]?.WorkspaceMounted && windows[0]?.ProjectRoot === fixture &&
    windows[0]?.CatalogKnown && windows[0]?.ProjectsTabs, 'The workspace did not open with its tabs in Projects.');
  assert.equal(windows[0].TerminalRegions.length, 0, 'A fresh browser workspace must not create a terminal.');
  assert.equal(windows[0].BottomZones, 0, 'A browser workspace must not have a bottom zone.');
  await page.evaluate(() => check.OpenTerminal());
  windows = await until(snapshot, windows => windows[0]?.TerminalRegions.length === 1 && windows[0].TerminalRegions[0] === 'center' &&
    windows[0].Terminals[0]?.Text.includes('fixture'), 'The explicit terminal did not open in its workspace tab group.');
  console.log('PASS Projects-only browser tabs, empty startup and explicit terminal creation');
  await page.evaluate(() => check.CheckTerminalDrawing());
  console.log('PASS batched terminal drawing matches the existing renderer pixel for pixel');
  const terminal = windows[0].Terminals[0];
  await page.mouse.click(terminal.Position.X + 40, terminal.Position.Y + 48);
  await page.keyboard.type("printf 'browser-%s\\n' vt"); await page.keyboard.press('Enter');
  await until(snapshot, windows => windows[0].Terminals[0].Text.includes('browser-vt'), 'Host PTY output did not reach the WASM terminal.');
  await page.keyboard.type("printf '\\033[31mRED\\033[32mGREEN\\033[0m\\n'; stty size"); await page.keyboard.press('Enter');
  windows = await until(snapshot, windows => {
    const terminal = windows[0].Terminals[0];
    return terminal.Text.includes('REDGREEN') && terminal.Frame.Colors.filter(color => color !== 0).length >= 2 &&
      terminal.Text.split('\n').some(line => line.trim() === `${terminal.Grid.Rows} ${terminal.Grid.Columns}`);
  }, 'ANSI colors or the host PTY dimensions do not match the WASM terminal.');
  assert.equal(windows[0].Terminals[0].Frame.Columns, windows[0].Terminals[0].Grid.Columns);
  assert.equal(windows[0].Terminals[0].Frame.Rows, windows[0].Terminals[0].Grid.Rows);
  console.log('PASS ANSI colors and matching browser, VT and host PTY dimensions');
  disconnected = true;
  for (const { route, server } of sockets) { route.close({ code: 1012, reason: 'Acceptance network interruption' }); server.close({ code: 1012, reason: 'Acceptance network interruption' }); }
  await new Promise(resolve => setTimeout(resolve, 500)); disconnected = false;
  // Input typed while the socket is still re-establishing is dropped, and a slow runner takes longer than a fixed pause:
  // type again every few seconds until the shell answers, and report what the terminal showed if it never does.
  let reconnected = false;
  for (let attempt = 0; attempt < 6 && !reconnected; attempt++) {
    await new Promise(resolve => setTimeout(resolve, 1500));
    await page.keyboard.type("printf 'browser-%s\\n' reconnected"); await page.keyboard.press('Enter');
    try { await until(snapshot, windows => windows[0].Terminals[0].Text.includes('browser-reconnected'), 'waiting'); reconnected = true; } catch {}
  }
  if (!reconnected) throw new Error(`The browser terminal did not reconnect to its host shell. It showed: ${JSON.stringify((await snapshot())[0]?.Terminals[0]?.Text.slice(-400))}`);
  await page.evaluate(() => check.OpenDocument('hello.txt'));
  windows = await until(snapshot, windows => windows[0].Editors[0]?.Recordings > 0 && windows[0].Editors[0].Clickable, 'Scintilla did not draw the host file.');
  const editor = windows[0].Editors[0];
  await page.mouse.click(editor.Position.X + 100, editor.Position.Y + 40);
  await page.keyboard.press('End'); await page.keyboard.type(' edited in WASM');
  await until(snapshot, windows => windows[0].Editors[0].Text.includes('edited in WASM'), 'Browser typing did not edit the document.');
  await page.keyboard.press(`${command}+s`);
  await until(() => fs.readFile(path.join(fixture, 'hello.txt'), 'utf8'), text => text.includes('edited in WASM'), 'Saving did not update the host file.');
  await page.keyboard.type(' local conflict');
  // The host edit below announces itself at once, so the keys have to be in the editor before it is made.
  await until(snapshot, windows => windows[0].Editors[0].IsModified && windows[0].Editors[0].Text.includes('local conflict'), 'The browser document did not take the unsaved edit.');
  await fs.writeFile(path.join(fixture, 'hello.txt'), 'External host edit\n');
  await page.keyboard.press(`${command}+s`);
  await until(snapshot, windows => windows[0].Messages.some(message => message?.includes('changed on disk')), 'The browser did not report the save conflict.');
  assert.equal(await fs.readFile(path.join(fixture, 'hello.txt'), 'utf8'), 'External host edit\n');
  assert.ok((await snapshot())[0].Editors[0].Text.includes('local conflict'));
  console.log('PASS browser Scintilla input/save/conflict and Ghostty host PTY reconnect');

  for (const [encoded, width, height, text] of [[pdfFixture(), 200, 120, 'Browser PDF fixture'], [pdfFixture(90), 120, 200, 'Browser PDF fixture'], [pdfFixture(0, '10 20 180 110'), 170, 90, 'Browser PDF fixture'], [pdfFixture(0, '', true), 200, 120, '🚀é']]) {
    const preview = await page.evaluate(async bytes => {
      const renderer = await import('./tereditor.js');
      const pages = JSON.parse(await renderer.readPdf(bytes));
      const pixels = JSON.parse(await renderer.renderPdf(bytes, 2));
      return { pages, pixels: pixels.map(page => ({ Width: page.Width, Height: page.Height, Bytes: atob(page.Pixels).length, Dark: [...atob(page.Pixels)].some(value => value.charCodeAt(0) !== 255) })) };
    }, encoded.toString('base64'));
    assert.equal(preview.pages[0].Width, width); assert.equal(preview.pages[0].Height, height);
    assert.ok(preview.pages[0].Text.includes(text)); assert.equal(preview.pages[0].Boxes.length, preview.pages[0].Text.length);
    assert.equal(preview.pixels[0].Width, width * 2); assert.equal(preview.pixels[0].Height, height * 2); assert.ok(preview.pixels[0].Dark);
  }
  assert.match(await page.evaluate(async () => (await import('./tereditor.js')).renderMermaid('flowchart LR\nA[Browser] --> B[Host]', '{}')), /<svg.*Browser/s);
  await page.evaluate(() => check.OpenDocument('sample.pdf')); await page.evaluate(() => check.OpenDocument('diagram.md'));
  console.log('PASS browser PDFium text, Unicode, rotation/crop, pixels and Mermaid worker');
  await page.evaluate(() => check.OpenSettings('Plugins'));
  await page.waitForFunction(async () => JSON.parse(await check.SettingsText()).length > 0);
  await page.keyboard.press('Escape');
  await page.waitForFunction(async () => JSON.parse(await check.SettingsText()).length === 0);
  console.log('PASS browser modal plugin settings and keyboard dismissal');
  await answered('Enabling the external plugin', page.evaluate(() => check.EnablePlugin('outsider')));
  await answered('Enabling the EPUB plugin', page.evaluate(() => check.EnablePlugin('epub-reader')));
  await until(snapshot, windows => windows[0].Plugins.includes('epub-reader'), 'The browser did not activate a plugin that was off.');
  await until(() => fs.readFile(path.join(scratch, 'state/state.json'), 'utf8'), text => /"outsider"/.test(text) && /"epub-reader"/.test(text), 'The host did not persist the plugin choices.');
  assert.ok(!(await snapshot())[0].Plugins.includes('outsider'), 'An enabled external plugin must stay refused, with nothing mounted.');
  console.log('PASS browser plugin UI activation, host settings persistence and external plugin refusal');

  const watched = JSON.parse(await answered('The watched replay', page.evaluate(() => check.CheckWatchedReplay())));
  assert.equal(watched.Watching, true);
  assert.equal(watched.Renderer, "skia");
  assert.equal(watched.Columns, 100); assert.equal(watched.Rows, 30);
  assert.match(watched.Text, /RECORDED_SCREEN/); assert.match(watched.Text, /Working 5UPDATE_SCREEN/);
  console.log('PASS browser read-only alternate-screen replay before live cursor updates, without takeover or resize');
  assert.ok(await page.evaluate(() => JSON.parse(localStorage.getItem('tereditor:profile')).Windows.length > 0));
  assert.deepEqual(errors, []);
  console.log('PASS browser profile persistence');
  }
} finally {
  await browser?.close();
  if (host && host.exitCode === null && host.signalCode === null) { const stopped = once(host, 'exit'); host.kill('SIGINT'); await stopped; }
  await fs.rm(scratch, { recursive: true, force: true });
}
