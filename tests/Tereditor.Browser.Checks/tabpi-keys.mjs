// Headless check of how a key saved in Model providers reaches the Pi inside a browser tab: tabpi/agent.mjs bundled as
// browser-assets.cs bundles it, over an in-memory file system laid out as the host's key store writes it, with a fetch
// that records every request and refuses the network. Needs the browser project's node_modules, no browser and no .NET.
//   node tests/Tereditor.Browser.Checks/tabpi-keys.mjs [browser project directory]
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const project = path.resolve(process.argv[2] ?? path.join(root, 'src/Tereditor.Browser'));

// Installed before the bundle loads: the agent keeps the fetch it first sees, so no request can leave this process.
const requests = [];
globalThis.fetch = async (input, init) => {
  const request = new Request(input, init);
  requests.push({ url: request.url, headers: [...request.headers].map(([name, value]) => `${name}: ${value}`).join('\n'), body: await request.text() });
  return new Response(JSON.stringify({ type: 'error', error: { type: 'invalid_request_error', message: 'refused by the check' } }),
    { status: 400, headers: { 'content-type': 'application/json' } });
};

const { build } = await import(pathToFileURL(path.join(project, 'node_modules/esbuild/lib/main.js')).href);
const temporary = await fs.mkdtemp(path.join(os.tmpdir(), 'tereditor-tabpi-keys-'));
let createPi;
try {
  const outfile = path.join(temporary, 'tabpi.mjs');
  const alias = { 'node:zlib': './tabpi/zlib-stub.mjs' };
  if (existsSync(path.join(project, 'tabpi/mistral-stub.mjs'))) alias['@mistralai/mistralai'] = './tabpi/mistral-stub.mjs';
  await build({ entryPoints: ['tabpi/agent.mjs'], absWorkingDir: project, bundle: true, format: 'esm', platform: 'browser', outfile, alias, logLevel: 'warning', define: { 'process.env.NODE_ENV': '"production"' } });
  ({ createPi } = await import(pathToFileURL(outfile).href));
} finally {
  await fs.rm(temporary, { recursive: true, force: true });
}

const AUTH = '/home/tab/.pi/agent/auth.json';
const KEYS = '/home/web_user/.tereditor/providers/keys';
const MODELS = '/home/web_user/.tereditor/providers/pi/agent/models.json';
const HOSTS = { anthropic: 'api.anthropic.com', openai: 'api.openai.com' };
const NO_MODEL = 'No model is available. Add an API key in Settings › Plugins › Model providers.';

function disk() {
  const files = new Map();
  return {
    files,
    // What the agent's simulated shell asks for as it starts.
    mkdir() {},
    stat(file) { if (!files.has(file)) throw new Error('ENOENT'); return {}; },
    writeFile(file, data) { files.set(file, new TextDecoder().decode(data)); },
    readFile(file) { if (!files.has(file)) throw new Error('ENOENT'); return new TextEncoder().encode(files.get(file)); },
    readdir(directory) {
      const names = [...files.keys()].filter(file => file.startsWith(directory + '/')).map(file => file.slice(directory.length + 1).split('/')[0]);
      if (!names.length) throw new Error('ENOENT');
      return ['.', '..', ...new Set(names)];
    }
  };
}

/** A tab with its own disk and one open chat, as TabPiLink opens it; `factory` opens another chat in a tab that has one. */
function tab({ chat = {}, seed = () => {}, plugin = true, factory } = {}) {
  const FS = factory?.FS ?? disk();
  const save = (provider, key) => FS.files.set(`${KEYS}/${provider}`, key);
  const remove = provider => FS.files.delete(`${KEYS}/${provider}`);
  const choose = provider => provider ? FS.files.set(MODELS, JSON.stringify({ providers: { [provider]: { apiKey: '!helper' } } })) : FS.files.delete(MODELS);
  seed({ FS, save, choose });
  // tabhost.js makes one factory per page and opens every chat from it.
  const pi = factory?.pi ?? createPi({ FS, authPath: AUTH, gitRun: async () => ({ exit: 0, out: new Uint8Array(), err: '' }) });
  const session = pi({ cwd: '/workspace/project', ...(plugin ? { providerKeys: KEYS, providerModels: MODELS } : {}), ...chat });
  const lines = [];
  let ids = 0;
  const next = async () => {
    let timer;
    const line = await Promise.race([session.next(), new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Pi did not answer')), 20000); })]);
    clearTimeout(timer);
    lines.push(line);
    return JSON.parse(line);
  };
  async function ask(command) {
    const id = String(++ids);
    session.send(JSON.stringify({ id, ...command }));
    for (;;) { const value = await next(); if (value.type === 'response' && value.id === id) return value; }
  }
  const providers = async () => [...new Set((await ask({ type: 'get_available_models' })).data.models.map(model => model.provider))].sort();
  /** One turn; the answer holds the requests it made and Pi's refusal, if it refused. */
  async function prompt() {
    const from = requests.length;
    const response = await ask({ type: 'prompt', message: 'hello' });
    if (response.success) while ((await next()).type !== 'agent_end');
    return { sent: requests.slice(from), error: response.error };
  }
  return { FS, pi, save, remove, choose, ask, providers, prompt, lines, session };
}

/** The turn asked this provider with this key, and the key went nowhere else. */
function sentTo(turn, provider, key) {
  assert.equal(turn.error, undefined);
  assert(turn.sent.some(request => new URL(request.url).host === HOSTS[provider] && request.headers.includes(key)), `No request to ${HOSTS[provider]} carried the key; asked: ${turn.sent.map(request => request.url).join(', ') || 'nothing'}.`);
}
function refused(turn, message = NO_MODEL) {
  assert.equal(turn.error, message);
  assert.deepEqual(turn.sent, []);
}

const A = 'sk-ant-check-first-1a2b', A2 = 'sk-ant-check-second-3c4d', O = 'sk-proj-check-openai-5e6f';
const secrets = [A, A2, O];
const opened = [];
const open = options => { const next = tab(options); opened.push(next); return next; };

const checks = {
  async 'a key in auth.json reaches its provider (the harness sees a request)'() {
    const t = open({ plugin: false, seed: ({ FS }) => FS.files.set(AUTH, JSON.stringify({ anthropic: { type: 'api_key', key: A } })) });
    sentTo(await t.prompt(), 'anthropic', A);
  },
  async 'a key saved in Model providers reaches its provider, and is copied nowhere'() {
    const t = open({ seed: ({ save }) => save('anthropic', A) });
    assert.deepEqual(await t.providers(), ['anthropic']);
    sentTo(await t.prompt(), 'anthropic', A);
    assert.deepEqual([...t.FS.files].filter(([, content]) => content.includes(A)).map(([file]) => file), [`${KEYS}/anthropic`]);
  },
  async 'a key added, replaced and removed while the chat is open counts at once'() {
    const t = open();
    refused(await t.prompt());
    t.save('anthropic', A);
    sentTo(await t.prompt(), 'anthropic', A);
    t.save('anthropic', A2);
    const replaced = await t.prompt();
    sentTo(replaced, 'anthropic', A2);
    assert(!replaced.sent.some(request => request.headers.includes(A)), 'The replaced key was sent again.');
    t.remove('anthropic');
    assert.deepEqual(await t.providers(), []);
    assert.equal((await t.ask({ type: 'get_state' })).data.model, null);
    refused(await t.prompt());
  },
  async 'each key goes only to its own provider, and a conversation does not change provider by itself'() {
    const t = open({ seed: ({ save }) => { save('anthropic', A); save('openai', O); } });
    assert.deepEqual(await t.providers(), ['anthropic', 'openai']);
    const first = await t.prompt();
    sentTo(first, 'anthropic', A);
    assert(!first.sent.some(request => request.headers.includes(O)), 'The other key was sent along.');
    t.remove('anthropic');
    refused(await t.prompt(), 'The key for this model was removed. Choose another model, or add the key again in Settings › Plugins › Model providers.');
    const other = (await t.ask({ type: 'get_available_models' })).data.models[0];
    assert.equal((await t.ask({ type: 'set_model', provider: other.provider, modelId: other.id })).success, true);
    const second = await t.prompt();
    sentTo(second, 'openai', O);
    assert(!second.sent.some(request => request.headers.includes(A) || new URL(request.url).host === HOSTS.anthropic), 'The removed provider was asked again.');
  },
  async 'a chat that sent nothing yet takes the provider that has a key'() {
    const t = open({ chat: { model: 'anthropic/claude-sonnet-4-5' }, seed: ({ save }) => save('openai', O) });
    sentTo(await t.prompt(), 'openai', O);
  },
  async 'a chosen model source is the only provider used, also over the chat\'s model'() {
    const t = open({ chat: { model: 'anthropic/claude-sonnet-4-5' }, seed: ({ save, choose }) => { save('anthropic', A); save('openai', O); choose('openai'); } });
    assert.deepEqual(await t.providers(), ['openai']);
    const turn = await t.prompt();
    sentTo(turn, 'openai', O);
    assert(!turn.sent.some(request => request.headers.includes(A)), 'A key outside the model source was sent.');
    t.choose(null);
    assert.deepEqual(await t.providers(), ['anthropic', 'openai']);
    t.choose('anthropic');
    sentTo(await t.prompt(), 'anthropic', A);
  },
  async 'a model source the tab\'s Pi cannot use sends nothing and says so'() {
    const t = open({ seed: ({ save, choose }) => { save('anthropic', A); save('custom-gateway', O); choose('custom-gateway'); } });
    assert.deepEqual(await t.providers(), []);
    refused(await t.prompt(), 'Pi in the browser cannot use this model source yet. Choose another one in Settings › Plugins › Pi.');
  },
  async 'a chat opened with the plugin off changes nothing for a chat that has it'() {
    const first = open({ seed: ({ save }) => save('anthropic', A) });
    const second = open({ plugin: false, factory: first });
    refused(await second.prompt());
    assert.deepEqual(await first.providers(), ['anthropic']);
    sentTo(await first.prompt(), 'anthropic', A);
  },
  async 'a half-written key and a plugin that is off give nothing'() {
    refused(await open({ seed: ({ FS }) => FS.files.set(`${KEYS}/anthropic.42.tmp`, A) }).prompt());
    refused(await open({ plugin: false, seed: ({ save }) => save('anthropic', A) }).prompt());
  },
  async 'every bundled provider\'s key is offered'() {
    const source = await fs.readFile(path.join(root, 'src/Tereditor.Plugins.Providers/ModelProviders.cs'), 'utf8');
    const bundled = [...source.matchAll(/Other\("([a-z0-9-]+)",/g)].map(match => match[1]).sort();
    assert(bundled.length >= 10, 'The bundled providers were not found.');
    const t = open({ seed: ({ save }) => bundled.forEach(id => save(id, A)) });
    assert.deepEqual(await t.providers(), bundled);
  }
};

let failed = 0;
for (const [name, check] of Object.entries(checks)) {
  try { await check(); console.log('PASS tab Pi keys: ' + name); }
  catch (error) { failed++; console.log(`FAIL tab Pi keys: ${name}: ${error.message}`); }
}
// No key in anything Pi wrote to the chat, nor in any address or request body.
const written = opened.flatMap(t => t.lines).join('\n') + requests.map(request => request.url + request.body).join('\n');
for (const t of opened) t.session.close();
if (secrets.some(secret => written.includes(secret))) { failed++; console.log('FAIL tab Pi keys: a key is in a chat line, an address or a request body'); }
else console.log('PASS tab Pi keys: no key in any chat line, address or request body');
process.exit(failed ? 1 : 0);
