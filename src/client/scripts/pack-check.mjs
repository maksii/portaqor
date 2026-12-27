// Installs the package like a consumer does, and checks its files, its types and that it loads. Run it with npm run pack:check.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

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
  npm(['install', '--offline', '--no-audit', '--no-fund', join(folder, packed.filename)]);
  await writeFile(
    join(folder, 'page.ts'),
    `import { createClient, isFinal, PortaqorError, saveFile, type Job, type JobState } from '@portaqor/client';
const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
portaqor.addEventListener('signedout', event => event.preventDefault());
const result = await portaqor.run<{ title: string }>('case.update', { id: 1 }, { file: new Blob([]) });
const title: string | undefined = result?.title;
const job: Job<{ rows: number }> = await portaqor.startJob<{ rows: number }>('case.import');
const end: JobState<{ rows: number }> = await job.finished(state => isFinal(state.state));
const rows: number | undefined = end.result?.rows;
portaqor.follow({ messages: true }, { onMessage: ({ type }) => type.trim() }).close();
await job.finished(undefined, { onMessage: ({ type }) => type.trim() });
saveFile(await portaqor.download('case.file'));
portaqor.follow({ jobs: [job], scopes: [{ name: 'case', key: '1' }] }, { onChanged: ({ key }) => key.trim() }).close();
if (new PortaqorError('denied').code === 'denied') console.log(title, rows);
`,
  );
  for (const [module, moduleResolution] of [['ESNext', 'Bundler'], ['NodeNext', 'NodeNext']]) {
    node(join(root, 'node_modules/typescript/bin/tsc'), [
      '--noEmit', '--strict', '--target', 'ES2022', '--lib', 'ES2022,DOM', '--types', '', '--module', module, '--moduleResolution', moduleResolution, 'page.ts',
    ]);
  }
  await writeFile(join(folder, 'load.js'), `import * as client from '@portaqor/client'; console.log(Object.keys(client).sort().join());`);
  assert.equal(node('load.js', []).trim(), 'PortaqorError,createClient,isFinal,newKey,saveFile,version');
  console.log(`${packed.filename}: ${names.length} files, ${packed.size} bytes`);
} catch (error) {
  // The compiler writes its messages to the standard output.
  console.error(error.stdout ?? '');
  throw error;
} finally {
  await rm(folder, { recursive: true, force: true });
}
