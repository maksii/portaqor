// Installs the package like a consumer does, and checks its files, its types and that it loads. Run it with npm run pack:check.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFile, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const root = fileURLToPath(new URL('..', import.meta.url));
const { version } = JSON.parse(await readFile(join(root, 'package.json'), 'utf8'));
const folder = await mkdtemp(join(tmpdir(), 'portaqor-client-'));
const node = (script, args, cwd = folder) => execFileSync(process.execPath, [script, ...args], { cwd, encoding: 'utf8' });
const npm = (args, cwd) => node(process.env.npm_execpath, args, cwd);

try {
  const [packed] = Object.values(JSON.parse(npm(['pack', '--json', '--pack-destination', folder], root)));
  const names = packed.files.map(file => file.path);
  const files = [`portaqor-client-${version}.js`, `portaqor-client-${version}.classic.js`];
  for (const name of ['LICENSE', 'README.md', 'dist/types/index.d.ts', ...files.flatMap(file => [`dist/${file}`, `dist/${file}.map`])]) {
    assert.ok(names.includes(name), `${name} is missing in the package.`);
  }
  assert.deepEqual(names.filter(name => !/^(LICENSE|README\.md|package\.json|dist\/.*)$/.test(name)), []);

  await writeFile(join(folder, 'package.json'), '{ "private": true, "type": "module" }');
  npm(['install', '--offline', '--ignore-scripts', '--no-audit', '--no-fund', join(folder, packed.filename)]);
  for (const file of ['case-editor.ts', 'case-board-app.ts', 'case-board.js']) {
    await copyFile(join(root, '../../samples/browser', file), join(folder, file));
  }
  await writeFile(
    join(folder, 'page.ts'),
    `import { createClient, isFinal, PortaqorError, saveFile, type Job, type JobState, type TokenRequest } from '@portaqor/client';
declare function tokenForPortal(request: TokenRequest): Promise<string | null>;
const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor', jobStorage: () => sessionStorage });
const app = createClient({
  url: 'https://api.example.com', site: 'customers', clientId: 'portaqor', sessionScope: 'account-editor',
  tokenProvider: ({ clientId, signal, forceRefresh }) => tokenForPortal({ clientId, signal, forceRefresh }),
});
app.endSession();
portaqor.addEventListener('signedout', event => event.preventDefault());
const result = await portaqor.run<{ title: string }>('case.update', { id: 1 }, { file: new Blob([]) });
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
portaqor.close();
if (new PortaqorError('denied').code === 'denied') console.log(title, rows);
`,
  );
  for (const [module, moduleResolution] of [['ESNext', 'Bundler'], ['NodeNext', 'NodeNext']]) {
    node(join(root, 'node_modules/typescript/bin/tsc'), [
      '--noEmit', '--strict', '--target', 'ES2022', '--lib', 'ES2022,DOM', '--types', '', '--module', module, '--moduleResolution', moduleResolution,
      'page.ts', 'case-editor.ts', 'case-board-app.ts',
    ]);
  }
  // Server-rendered apps import before there is a page. Only constructing a client should start work.
  await writeFile(join(folder, 'load.js'), `
import assert from 'node:assert/strict';
for (const name of ['fetch', 'BroadcastChannel', 'setTimeout', 'setInterval']) {
  globalThis[name] = function () { throw Error('Import used ' + name); };
}
const globals = Object.getOwnPropertyNames(globalThis);
const client = await import('@portaqor/client');
assert.equal(client, await import('@portaqor/client'));
assert.deepEqual(Object.getOwnPropertyNames(globalThis), globals);
await import('./node_modules/@portaqor/client/dist/${files[1]}');
const classic = globalThis.Portaqor;
assert.deepEqual(Object.keys(classic).sort(), Object.keys(client).sort());
for (const name of Object.keys(client)) assert.equal(typeof classic[name], typeof client[name]);
assert.equal(classic.version, client.version);
await import('./node_modules/@portaqor/client/dist/${files[1]}?again');
assert.equal(globalThis.Portaqor, classic);
console.log(Object.keys(client).sort().join());
`);
  assert.equal(node('load.js', []).trim(), 'PortaqorError,createClient,isFinal,newKey,saveFile,version');
  // Importing helpers alone should leave the transport, token, storage and live code out of an app.
  const { outputFiles: [helpers] } = await build({
    stdin: {
      contents: "export { isFinal, newKey, PortaqorError, saveFile, version } from '@portaqor/client';",
      resolveDir: folder,
    },
    write: false, bundle: true, minify: true, legalComments: 'none', platform: 'browser', format: 'esm', target: 'es2022',
  });
  assert.ok(helpers.contents.length <= 1536, `Helpers alone bundled to ${helpers.contents.length} bytes.`);
  // Both entry points for the browser tests must come from the very same installed archive.
  const examples = process.env.PORTAQOR_BROWSER_EXAMPLES;
  if (examples) {
    await copyFile(join(folder, 'node_modules/@portaqor/client/dist', files[1]), join(examples, 'portaqor-client.classic.js'));
    await writeFile(join(folder, 'app.ts'), `
export { createClient } from '@portaqor/client';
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
