// Builds the full and core clients and the optional browser helpers as modules and classic scripts.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { chmod, copyFile, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { build } from 'esbuild';
import { times } from '../src/time.ts';

const root = fileURLToPath(new URL('..', import.meta.url));
const { name, version, exports, jsdelivr, dependencies } = JSON.parse(await readFile(`${root}package.json`, 'utf8'));
const licence = await readFile(`${root}LICENSE`, 'utf8');
// The licence asks for its whole text in every copy, and a link to it can die. One line for each paragraph is enough.
const banner = `/*! ${name} ${version}\n${licence.trim().replaceAll(/(?<!\n)\n(?!\n)/g, ' ').replaceAll('\n\n', '\n')}\n*/`;
const base = `portaqor-client-${version}`;

// Publish a plain object of the exports, without a CommonJS wrapper. The names come from the module that was built before, because
// the namespace object of esbuild needs a getter for each of them and a helper.
// Skip initialization on a repeat load. Check the property first so a page-owned getter is never invoked.
function classic(entry, global, names) {
  const list = names.join(', ');
  return {
    stdin: {
      contents: `import { ${list} } from './src/${entry}.ts'; globalThis.${global} = { ${list} };`,
      resolveDir: root,
      sourcefile: entry === 'index' ? 'classic.js' : entry + '.classic.js',
    },
    banner: { js: `${banner}\n;(()=>{"use strict";if("${global}" in globalThis||typeof ${global}!=="undefined")return;` },
    footer: { js: '})();' },
  };
}

// Longer names of members that only the client itself uses. They are shortened in the bundles. The check below refuses a name
// that the types show to a page. Never add a name of the browser or of the server's JSON.
const internal = [
  'turn', 'checkExpiry', 'uploads', 'notify',
  'resetEarly', 'silent', 'pollingSince', 'switching', 'asked', 'broken', 'delay', 'first', 'behind', 'closed',
  'allowLongDownload', 'downloading', 'started', 'attempt', 'running', 'limit', 'stop', 'signedIn',
  'suspended', 'opened', 'tokens', 'pace', 'transport', 'pause',
  'jobKey', 'sending', 'uncertain', 'defer', 'validateKey', 'recovered', 'mayRenew', 'known', 'compare', 'check', 'discard',
  'prepare', 'accepted', 'unused', 'readJob', 'interrupt', 'wake', 'busy', 'steady', 'wall', 'requested', 'lifetime', 'touched',
  'retryAt', 'belongsTo', 'rememberedAs', 'announce', 'subscribe', 'tasks', 'resolved', 'starting', 'explicit', 'pending',
  'handlers', 'ended', 'returned', 'expired', 'lost', 'rest', 'names', 'full', 'ends', 'again', 'due', 'forget', 'sendPresence', 'turnPresence',
];

// Tests shorten the delays. In both bundles they are private constants, so let esbuild
// inline them at each use. Keep the clock helpers and their source maps from time.ts.
const timings = {
  name: 'timings',
  setup({ onResolve, onLoad }) {
    const members = Object.entries(times).map(([name, value]) => `${name} = ${value}`).join(', ');
    onResolve({ filter: /^\.\/time\.ts$/, namespace: 'file' }, () => ({ path: 'time.ts', namespace: 'timings' }));
    onLoad({ filter: /.*/, namespace: 'timings' }, () => ({
      contents: `export * from './src/time.ts'; export const enum times { ${members} }`,
      resolveDir: root,
      loader: 'ts',
    }));
  },
};

function check(condition, message) {
  if (!condition) {
    throw new Error(message);
  }
}

await rm(`${root}dist`, { recursive: true, force: true });

async function bundle(entry, global, format, name, aim, names) {
  const { metafile } = await build({
    ...(format === 'iife' ? classic(entry, global, names) : { entryPoints: [`${root}src/${entry}.ts`], banner: { js: banner } }),
    outfile: `${root}dist/${name}`,
    bundle: true,
    metafile: true,
    plugins: [timings],
    minify: true,
    ...(entry !== 'browser' && { mangleProps: new RegExp(`^(${internal.join('|')})$`) }),
    // The classic entry already wraps the entire script in a strict function and exports through globalThis.
    format: 'esm',
    platform: 'browser',
    // Browsers of the last two years.
    target: ['chrome131', 'edge131', 'firefox133', 'safari18.2'],
    sourcemap: 'linked',
    legalComments: 'none',
    logLevel: 'warning',
  });
  const text = await readFile(`${root}dist/${name}`, 'utf8');
  const size = gzipSync(text, { level: 9 }).length;
  if (entry !== 'browser') check(text.includes(`"${version}"`), 'src/version.ts and package.json name different versions.');
  check(!/\beval\(|new Function|innerHTML|outerHTML|insertAdjacentHTML|document\.write|localStorage|sessionStorage|indexedDB|document\.cookie/.test(text),
    `${name} uses something that is not allowed in a portal page.`);
  console.log(`${entry === 'index' ? 'full' : entry} ${name}: ${text.length} bytes, ${size} after gzip`);
  if (entry === 'core') check(size <= aim, `${name} exceeds the ${aim} byte core gzip budget by ${size - aim}.`);
  if (size > aim) console.warn(`NOTICE: ${name} is ${size - aim} bytes over its aim of ${aim} after gzip. The build goes on.`);
  return { files: Object.keys(metafile.inputs), names: Object.values(metafile.outputs).flatMap(output => output.exports) };
}

check(exports['.'].default === `./dist/${base}.js`, 'package.json does not point to the client.');
check(exports['./core'].default === `./dist/${base}.core.js`, 'package.json does not point to the core client.');
check(exports['./browser'].default === `./dist/${base}.browser.js`, 'package.json does not point to the browser helpers.');
check(jsdelivr === `./dist/${base}.classic.js`, 'The CDN default must be the classic client.');
check(dependencies === undefined, 'The client must not have dependencies.');

let api = {};
for (const format of ['esm', 'iife']) {
  const suffix = format === 'esm' ? '.js' : '.classic.js';
  const full = await bundle('index', 'Portaqor', format, base + suffix, 22 * 1024, api.full);
  const core = await bundle('core', 'PortaqorCore', format, base + '.core' + suffix, 15 * 1024, api.core);
  const helpers = await bundle('browser', 'PortaqorBrowser', format, base + '.browser' + suffix, 3 * 1024, api.helpers);
  api = { full: full.names, core: core.names, helpers: helpers.names };
  for (const file of core.files) check(!/\/(client|mount|conversation|notifications|queue|saved|store)\.ts$/.test(file),
    `Core unexpectedly includes ${file}.`);
  // The helpers receive the page's client. They must never ship another copy, even in a worker.
  for (const file of helpers.files) check(!core.files.includes(file) && !full.files.includes(file), `The browser helpers and client both include ${file}.`);
}

// A portal does not have the source maps, so the files for it end without the reference. Everything else is the same, and the CDN has these bytes too.
await mkdir(`${root}dist/web`);
const hashes = {};
for (const name of ['.classic.js', '.core.classic.js', '.browser.classic.js', '.js', '.core.js', '.browser.js'].map(suffix => base + suffix)) {
  const text = await readFile(`${root}dist/${name}`, 'utf8');
  const reference = `//# sourceMappingURL=${name}.map\n`;
  check(text.endsWith(reference), `Unexpected source map in ${name}.`);
  const content = text.slice(0, -reference.length);
  await writeFile(`${root}dist/web/${name}`, content);
  hashes[name] = 'sha384-' + createHash('sha384').update(content).digest('base64');
}
await writeFile(`${root}dist/web/integrity.json`, JSON.stringify({ version, files: hashes }, null, 2) + '\n');
await copyFile(`${root}scripts/web-file.mjs`, `${root}dist/web-file.js`);
await chmod(`${root}dist/web-file.js`, 0o755);

// The fake for the tests of a page runs in Node only, so it is neither minified nor a file of the portal.
await build({
  entryPoints: [`${root}testing/index.ts`], outfile: `${root}dist/testing/index.js`, banner: { js: banner },
  bundle: true, format: 'esm', platform: 'node', target: 'node24', legalComments: 'none', logLevel: 'warning',
});

for (const config of ['types', 'testing']) {
  execFileSync(process.execPath, [`${root}node_modules/typescript/bin/tsc`, '-p', `${root}tsconfig.${config}.json`], { stdio: 'inherit' });
}
// Whoever writes a browser test need not have the types of Node.
check(!/node:|\bBuffer\b|reference types/.test(await readFile(`${root}dist/testing/index.d.ts`, 'utf8')), 'The types of portaqor/testing need the types of Node.');

const shown = await readFile(`${root}src/index.ts`, 'utf8') + await readFile(`${root}src/core.ts`, 'utf8');
for (const [, file] of shown.matchAll(/ from '\.\/(\w+)\.ts'/g)) {
  const types = await readFile(`${root}dist/types/${file}.d.ts`, 'utf8');
  for (const name of internal) {
    // The transport is internal, and pages get only a function of it.
    check(file === 'transport' || !new RegExp(String.raw`^ +(?:readonly )?${name}\??[:(<]`, 'm').test(types), `${file}.ts shows ${name} to pages, but the bundles shorten it.`);
  }
}
