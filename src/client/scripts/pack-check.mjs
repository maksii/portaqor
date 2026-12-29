// Installs the package like a consumer does, and checks its files, its types and that it loads. Run it with npm run pack:check.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFile, mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { gzipSync } from 'node:zlib';
import { build } from 'esbuild';

const root = fileURLToPath(new URL('..', import.meta.url));
const { version } = JSON.parse(await readFile(join(root, 'package.json'), 'utf8'));
const folder = await mkdtemp(join(tmpdir(), 'portaqor-client-'));
const node = (script, args, cwd = folder) => execFileSync(process.execPath, [script, ...args], { cwd, encoding: 'utf8' });
const npm = (args, cwd) => node(process.env.npm_execpath, args, cwd);

try {
  const [packed] = Object.values(JSON.parse(npm(['pack', '--json', '--pack-destination', folder], root)));
  assert.equal(packed.name, 'portaqor');
  assert.equal(packed.version, version);
  const names = packed.files.map(file => file.path);
  const base = `portaqor-client-${version}`;
  const files = [base, base + '.core', base + '.browser'].flatMap(entry => [`${entry}.js`, `${entry}.classic.js`]);
  const declarations = ['dist/types/index.d.ts', 'dist/types/core.d.ts', 'dist/types/browser.d.ts', 'dist/testing/index.d.ts', 'dist/testing/index.js'];
  for (const name of ['LICENSE', 'README.md', ...declarations, 'dist/web-file.js', 'dist/web/integrity.json',
    ...files.flatMap(file => [`dist/${file}`, `dist/${file}.map`, `dist/web/${file}`])]) {
    assert.ok(names.includes(name), `${name} is missing in the package.`);
  }
  // Whoever copies one file must get the whole licence with it.
  const licence = (await readFile(join(root, 'LICENSE'), 'utf8')).trim().replaceAll(/\s+/g, ' ');
  for (const file of [...files, ...files.map(name => `web/${name}`), 'testing/index.js']) {
    const text = (await readFile(join(root, 'dist', file), 'utf8')).replaceAll(/\s+/g, ' ');
    assert.ok(text.startsWith(`/*! portaqor ${version} ${licence} */`), `${file} does not start with the full licence.`);
  }
  assert.deepEqual(names.filter(name => !/^(LICENSE|README\.md|package\.json|dist\/.*)$/.test(name)), []);

  await writeFile(join(folder, 'package.json'), '{ "private": true, "type": "module" }');
  npm(['install', '--offline', '--ignore-scripts', '--no-audit', '--no-fund', join(folder, packed.filename)]);
  const manifest = JSON.parse(await readFile(join(folder, 'node_modules/portaqor/package.json'), 'utf8'));
  assert.ok(manifest.description.includes('Power Pages'));
  assert.ok(manifest.keywords.includes('power-pages'));
  assert.equal(manifest.homepage, 'https://maksii.github.io/portaqor/guides/browser-integration.html');
  for (const file of ['case-editor.ts', 'case-board-app.ts', 'case-board.js']) {
    await copyFile(join(root, '../../samples/browser', file), join(folder, file));
  }
  await writeFile(
    join(folder, 'page.ts'),
    `import { createClient, isFinal, PortaqorError, saveFile, type ClientOptions, type Job, type JobState, type TokenRequest } from 'portaqor';
import { followNotifications } from 'portaqor/browser';
declare function tokenForPortal(request: TokenRequest): Promise<string | null>;
declare const storage: ReturnType<NonNullable<ClientOptions['jobStorage']>>;
const compatible: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> = storage;
const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor', jobStorage: () => sessionStorage });
const app = createClient({
  url: 'https://api.example.com', site: 'customers', clientId: 'portaqor', sessionScope: 'account-editor',
  tokenProvider: ({ clientId, signal, forceRefresh }) => tokenForPortal({ clientId, signal, forceRefresh }),
  jobStorage: () => compatible, queueStorage: false, revealJobNamesBeforeSignIn: false, tabSyncUserId: false,
  timeout: 15, attemptTimeout: 4, slowAfter: 2, onSlow: () => {},
  frameInput: false, idleAfter: 600, jobKeepsActive: false, hiddenAfter: 0, keepPresenceWhenHidden: false,
  liveTransport: 'poll', pollInterval: 5, hiddenPollInterval: 20, presenceDetails: false, retry: false,
});
app.mount({ messages: true, presenceDetails: false }, { restore: false, messageKeyLimit: 10 }).close();
app.endSession();
portaqor.addEventListener('signedout', event => event.preventDefault());
const result = await portaqor.run<{ title: string }>('case.update', { id: 1 }, { file: new Blob([]), retry: false });
const title: string | undefined = result?.title;
const job: Job<{ rows: number }> = await portaqor.startJob<{ rows: number }>('case.import', {}, { remember: 'import' });
const resumed = await portaqor.resumeJob<{ rows: number }>('import');
if (resumed) portaqor.forgetJob('import', resumed);
const end: JobState<{ rows: number }> = await job.finished(state => isFinal(state.state));
const rows: number | undefined = end.result?.rows;
portaqor.follow({ messages: true }, { onMessage: ({ type }) => type.trim() }).close();
await job.finished(undefined, { onMessage: ({ type }) => type.trim() });
saveFile(await portaqor.download('case.file'));
portaqor.follow({ jobs: [job], scopes: [{ name: 'case', key: '1' }] }, { onChanged: ({ key }) => key.trim() }).close();
const view = portaqor.mount({ scopes: [{ name: 'case', key: '1' }], notifications: ['comment', 'board.review'] }, {
  read: signal => portaqor.run<{ title: string }>('case.read', { id: '1' }, { signal }),
  onData: row => row?.title.trim(),
  onMessage: message => { message.deliveryId?.trim(); },
});
const saved: Promise<void | undefined> = view.once('save', signal => portaqor.run<void>('case.update', {}, { signal }));
view.refresh();
view.close();
followNotifications(portaqor, { notifications: ['case.deadline'] }, {
  describe: message => ({ title: message.type }),
  fallback: (message, notice) => { console.log(message.deliveryId, notice.title); },
}).close();
portaqor.close();
if (new PortaqorError('denied').code === 'denied') console.log(title, rows);
`,
  );
  // A renamed property must fail here, so an expected error that does not come fails this check.
  await writeFile(join(folder, 'contract.ts'), `
import { createClient, type Client, type JobEnded } from 'portaqor';
interface Contract {
  operations: { 'order.read': { input: { orderId: string }; result: { title: string } } };
  jobs: { 'order.export': { input: { orderId: string }; result: { rows: number }; progress: unknown; inputs: { approval: { approved: boolean } } } };
  scopes: 'order';
  messages: { 'order.changed': { orderId: string } };
  states: {};
}
const client: Client<Contract> = createClient<Contract>({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
const title: string | undefined = (await client.run('order.read', { orderId: '1' }))?.title;
// @ts-expect-error
await client.run('order.read', { id: '1' });
// @ts-expect-error
await client.run('order.raed', { orderId: '1' });
const job = await client.startJob('order.export', { orderId: '1' });
await job.sendInput('approval', { approved: true });
// @ts-expect-error
await job.sendInput('approval', { approve: true });
client.follow({ scopes: [{ name: 'order', key: '1' }], notifications: ['job.ended'] }, {
  onMessage(message) {
    if (message.type === 'job.ended') show(message.data);
    else message.data.orderId.trim();
  },
});
function show(ended: JobEnded) { console.log(title, ended.record?.table); }
`);
  await writeFile(join(folder, 'core.ts'), `
import { createClient, type Client } from 'portaqor/core';
interface Contract {
  operations: { read: { input: { id: string }; result: { title: string } } };
  jobs: { report: { input: { id: string }; result: { rows: number } } };
  scopes: 'order';
}
const options = { url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' };
const client: Client<Contract> = createClient<Contract>({ ...options, liveTransport: 'poll' });
const title: string | undefined = (await client.run('read', { id: '1' }))?.title;
const job = await client.startJob('report', { id: '1' }, { retry: false });
const rows: number | undefined = (await job.state()).result?.rows;
client.follow({ scopes: [{ name: 'order', key: '1' }], jobs: [job] }, { onPresence: change => change.key.trim() }).close();
// @ts-expect-error The same contract protects core calls.
await client.run('read', { key: '1' });
// @ts-expect-error The core has no persistent storage.
createClient({ ...options, jobStorage: () => sessionStorage });
// @ts-expect-error Remembered starts require the full client.
await client.startJob('report', { id: '1' }, { remember: 'result' });
// @ts-expect-error No active-tab leases.
client.follow({ notifications: ['job.ended'] }, { onMessage() {} });
// @ts-expect-error No mounted views.
client.mount({ messages: true }, {});
// @ts-expect-error No queue.
client.queue('read', { id: '1' });
client.close();
`);
  await writeFile(join(folder, 'fake.ts'), `
import { createClient } from 'portaqor';
import { fakePortaqor, once, problem, type FakePortaqor } from 'portaqor/testing';
const fake: FakePortaqor = await fakePortaqor();
fake.operations['order.read'] = call => call.json.orderId ? { json: { title: 'A' } } : problem(400, 'invalid');
fake.operations['order.note'] = once(() => ({ json: null }));
const client = createClient({ url: fake.apiUrl, site: 'customers', clientId: 'portaqor', tokenProvider: fake.tokenProvider });
const order = await client.run<{ title: string }>('order.read', { orderId: '1' });
console.log(order?.title);
client.close();
await fake.stop();
`);
  await writeFile(join(folder, 'classic.ts'), `
declare const Portaqor: typeof import('portaqor');
declare const PortaqorCore: typeof import('portaqor/core');
PortaqorCore.createClient({ url: 'https://api.example.com', site: 'customers' }).close();
declare const PortaqorBrowser: typeof import('portaqor/browser');
const client = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers' });
PortaqorBrowser.browserCapabilities();
PortaqorBrowser.requestNotificationPermission();
client.close();
`);
  // Service workers have their own global types. A worker cannot rely on the page's DOM declarations.
  await writeFile(join(folder, 'worker.ts'), `
import { installNotificationClicks } from 'portaqor/browser';
installNotificationClicks();
`);
  for (const [module, moduleResolution] of [['ESNext', 'Bundler'], ['NodeNext', 'NodeNext']]) {
    const tsc = join(root, 'node_modules/typescript/bin/tsc');
    const flags = ['--noEmit', '--strict', '--target', 'ES2022', '--types', '', '--module', module, '--moduleResolution', moduleResolution];
    node(tsc, [...flags, '--lib', 'ES2022,DOM', 'page.ts', 'contract.ts', 'core.ts', 'fake.ts', 'classic.ts', 'case-editor.ts', 'case-board-app.ts']);
    node(tsc, [...flags, '--lib', 'ES2022,WebWorker', 'worker.ts']);
  }
  // Server-rendered apps import before there is a page. Only constructing a client should start work.
  await writeFile(join(folder, 'load.js'), `
import assert from 'node:assert/strict';
for (const name of ['fetch', 'BroadcastChannel', 'setTimeout', 'setInterval']) {
  globalThis[name] = function () { throw Error('Import used ' + name); };
}
const globals = Object.getOwnPropertyNames(globalThis);
const client = await import('portaqor');
const core = await import('portaqor/core');
assert.deepEqual(Object.keys(core), Object.keys(client));
const browser = await import('portaqor/browser');
assert.equal(client, await import('portaqor'));
assert.equal(browser, await import('portaqor/browser'));
assert.deepEqual(Object.getOwnPropertyNames(globalThis), globals);
async function checkClassic(file, global, api) {
  const path = './node_modules/portaqor/dist/' + file;
  await import(path);
  const classic = globalThis[global];
  assert.deepEqual(Object.keys(classic).sort(), Object.keys(api).sort());
  for (const name of Object.keys(api)) assert.equal(typeof classic[name], typeof api[name]);
  await import(path + '?again');
  assert.equal(globalThis[global], classic);
}
await checkClassic('${base}.browser.classic.js', 'PortaqorBrowser', browser);
await checkClassic('${base}.core.classic.js', 'PortaqorCore', core);
assert.equal('Portaqor' in globalThis, false);
await checkClassic('${base}.classic.js', 'Portaqor', client);
assert.equal(globalThis.Portaqor.version, client.version);
assert.deepEqual(Object.keys(browser).sort(), [
  'browserCapabilities', 'followNotifications', 'installNotificationClicks', 'requestNotificationPermission', 'signalR',
]);
console.log(Object.keys(client).sort().join());
`);
  assert.equal(node('load.js', []).trim(), 'PortaqorError,createClient,isFinal,newKey,saveFile,version');
  // The files for a portal can be uploaded unchanged, and their hashes are those that the CDN publishes.
  const installed = join(folder, 'node_modules/portaqor/dist');
  const web = JSON.parse(await readFile(join(installed, 'web/integrity.json'), 'utf8'));
  const published = JSON.parse(await readFile(join(root, '../../cdn/integrity.json'), 'utf8'));
  const byName = (left, right) => left.localeCompare(right);
  assert.deepEqual(Object.keys(web.files).toSorted(byName), files.toSorted(byName));
  for (const file of files) {
    const content = await readFile(join(installed, 'web', file), 'utf8');
    assert.ok(!content.includes('sourceMappingURL'), `web/${file} refers to a source map.`);
    assert.equal(content, (await readFile(join(installed, file), 'utf8')).replace(/\/\/# sourceMappingURL=.*\n$/, ''));
    const short = file.replace(`${base}.browser`, 'browser').replace(`${base}.core`, 'core').replace(base, 'client');
    if (short.startsWith('core.')) {
      for (const path of [file, 'web/' + file]) {
        assert.ok(gzipSync(await readFile(join(installed, path)), { level: 9 }).length <= 15 * 1024, path + ' over core budget.');
      }
    }
    assert.equal(web.files[file], 'sha384-' + createHash('sha384').update(content).digest('base64'));
    assert.equal(web.files[file], published.files[short], `cdn/${short} differs. Run node scripts/cdn.mjs --write.`);
  }
  // npm can start the command, and it puts the very same file into the source of a site.
  const site = join(folder, 'site/web-files');
  await mkdir(site, { recursive: true });
  const guid = '0c000000-0000-4000-8000-00000000000';
  await writeFile(join(site, 'theme.css.webfile.yml'),
    `adx_name: theme.css\nadx_parentpageid: ${guid}1\nadx_partialurl: theme.css\nadx_publishingstateid: ${guid}2\nadx_webfileid: ${guid}3\n`);
  npm(['exec', '--offline', '--', 'portaqor-web-file', '--site', 'site', 'client.classic']);
  assert.deepEqual(await readFile(join(site, `${base}.classic.js`)), await readFile(join(installed, `web/${base}.classic.js`)));
  assert.match(await readFile(join(site, `${base}.classic.js.webfile.yml`), 'utf8'), new RegExp(`adx_parentpageid: ${guid}1`));

  npm(['exec', '--offline', '--', 'portaqor-web-file', '--site', 'site', 'core', 'core.classic']);
  for (const suffix of ['.core.js', '.core.classic.js']) {
    assert.deepEqual(await readFile(join(site, base + suffix)), await readFile(join(installed, 'web', base + suffix)));
    assert.match(await readFile(join(site, base + suffix + '.webfile.yml'), 'utf8'), /adx_parentpageid:/);
  }

  // The fake of the package, and not only its source, must pass the tests of the client. The tests ask for the source, so this answers.
  assert.equal(node('fake.ts', []).trim(), 'A');
  await writeFile(join(folder, 'fake-core.ts'), (await readFile(join(folder, 'fake.ts'), 'utf8')).replace("from 'portaqor'", "from 'portaqor/core'"));
  assert.equal(node('fake-core.ts', []).trim(), 'A');
  await writeFile(join(folder, 'fake-hook.mjs'), `
import { registerHooks } from 'node:module';
import { pathToFileURL } from 'node:url';
const source = pathToFileURL(${JSON.stringify(join(root, 'testing/index.ts'))}).href;
const published = pathToFileURL(${JSON.stringify(join(folder, 'node_modules/portaqor/dist/testing/index.js'))}).href;
let used = false;
registerHooks({
  resolve(specifier, context, next) {
    const found = next(specifier, context);
    if (found.url !== source) return found;
    used = true;
    return { ...found, url: published, format: 'module' };
  },
});
process.on('exit', () => { if (used) console.log('uses the published fake'); });
`);
  const tests = (await readdir(join(root, 'tests/unit'))).filter(name => name.endsWith('.test.ts')).map(name => join('tests/unit', name));
  const report = execFileSync(process.execPath, ['--import', pathToFileURL(join(folder, 'fake-hook.mjs')).href, '--test', ...tests], { cwd: root, encoding: 'utf8' });
  assert.ok(report.includes('uses the published fake'), 'The tests of the client did not use the fake of the package.');
  // Importing helpers alone should leave the transport, token, storage and live code out of an app.
  const { outputFiles: [helpers] } = await build({
    stdin: {
      contents: "export { isFinal, newKey, PortaqorError, saveFile, version } from 'portaqor';",
      resolveDir: folder,
    },
    write: false, bundle: true, minify: true, legalComments: 'none', platform: 'browser', format: 'esm', target: 'es2022',
  });
  assert.ok(helpers.contents.length <= 1536, `Helpers alone bundled to ${helpers.contents.length} bytes.`);
  // Both entry points for the browser tests must come from the very same installed archive.
  const examples = process.env.PORTAQOR_BROWSER_EXAMPLES;
  if (examples) {
    await copyFile(join(folder, 'node_modules/portaqor/dist', base + '.classic.js'), join(examples, 'portaqor-client.classic.js'));
    await copyFile(join(folder, 'node_modules/portaqor/dist', base + '.browser.classic.js'), join(examples, 'portaqor-browser.classic.js'));
    await writeFile(join(folder, 'app.ts'), `
export { createClient } from 'portaqor';
export * as alerts from 'portaqor/browser';
export { mountCase } from './case-editor.ts';
export { mountBoard } from './case-board-app.ts';
`);
    await build({
      entryPoints: [join(folder, 'app.ts')], bundle: true, platform: 'browser', format: 'esm',
      outfile: join(examples, 'app.js'), target: 'es2022',
    });
  }
  console.log(`${packed.filename}: ${names.length} files, ${packed.size} bytes`);
} catch (error) {
  // The compiler writes its messages to the standard output.
  console.error(error.stdout ?? '');
  throw error;
} finally {
  await rm(folder, { recursive: true, force: true });
}
