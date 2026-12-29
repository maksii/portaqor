// Builds the client and the optional browser helpers as modules and classic scripts.
import { execFileSync } from 'node:child_process';
import { readFile, rm } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { build } from 'esbuild';
import { times } from '../src/time.ts';

const root = fileURLToPath(new URL('..', import.meta.url));
const { name, version, exports, jsdelivr, dependencies } = JSON.parse(await readFile(`${root}package.json`, 'utf8'));
const licence = await readFile(`${root}LICENSE`, 'utf8');
// Every visitor downloads this, so it names the licence instead of repeating it. The package and the repository hold the text.
const banner = `/*! ${name} ${version} | ${/^Copyright .+$/m.exec(licence)[0]} | MIT License: https://github.com/maksii/portaqor/blob/main/LICENSE */`;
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
      sourcefile: entry === 'index' ? 'classic.js' : 'browser.classic.js',
    },
    banner: { js: `${banner}\n;(()=>{"use strict";if("${global}" in globalThis||typeof ${global}!=="undefined")return;` },
    footer: { js: '})();' },
  };
}

// Longer names of members that only the client itself uses. They are shortened in the bundles. The check below refuses a name
// that the types show to a page. Never add a name of the browser or of the server's JSON.
const internal = [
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

async function bundle(entry, global, format, name, budget, names) {
  const { metafile } = await build({
    ...(format === 'iife' ? classic(entry, global, names) : { entryPoints: [`${root}src/${entry}.ts`], banner: { js: banner } }),
    outfile: `${root}dist/${name}`,
    bundle: true,
    metafile: true,
    plugins: [timings],
    minify: true,
    ...(entry === 'index' && { mangleProps: new RegExp(`^(${internal.join('|')})$`) }),
    format,
    platform: 'browser',
    // Browsers of the last two years.
    target: ['chrome131', 'edge131', 'firefox133', 'safari18.2'],
    sourcemap: 'linked',
    legalComments: 'none',
    logLevel: 'warning',
  });
  const text = await readFile(`${root}dist/${name}`, 'utf8');
  const size = gzipSync(text, { level: 9 }).length;
  check(size <= budget, `${name} has ${size} bytes after gzip. The budget is ${budget}.`);
  if (entry === 'index') check(text.includes(`"${version}"`), 'src/version.ts and package.json name different versions.');
  check(!/\beval\(|new Function|innerHTML|outerHTML|insertAdjacentHTML|document\.write|localStorage|sessionStorage|indexedDB|document\.cookie/.test(text),
    `${name} uses something that is not allowed in a portal page.`);
  console.log(`${name}: ${text.length} bytes, ${size} after gzip`);
  return { files: Object.keys(metafile.inputs), names: Object.values(metafile.outputs).flatMap(output => output.exports) };
}

check(exports['.'].default === `./dist/${base}.js`, 'package.json does not point to the client.');
check(exports['./browser'].default === `./dist/${base}.browser.js`, 'package.json does not point to the browser helpers.');
check(jsdelivr === `./dist/${base}.classic.js`, 'The CDN default must be the classic client.');
check(dependencies === undefined, 'The client must not have dependencies.');

let api = {};
for (const format of ['esm', 'iife']) {
  const suffix = format === 'esm' ? '.js' : '.classic.js';
  const core = await bundle('index', 'Portaqor', format, base + suffix, 16 * 1024, api.core);
  const helpers = await bundle('browser', 'PortaqorBrowser', format, base + '.browser' + suffix, 3 * 1024, api.helpers);
  api = { core: core.names, helpers: helpers.names };
  // The helpers receive the page's client. They must never ship another copy, even in a worker.
  for (const file of helpers.files) check(!core.files.includes(file), `The browser helpers and client both include ${file}.`);
}

execFileSync(process.execPath, [`${root}node_modules/typescript/bin/tsc`, '-p', `${root}tsconfig.types.json`], { stdio: 'inherit' });

const shown = await readFile(`${root}src/index.ts`, 'utf8');
for (const [, file] of shown.matchAll(/ from '\.\/(\w+)\.ts'/g)) {
  const types = await readFile(`${root}dist/types/${file}.d.ts`, 'utf8');
  for (const name of internal) {
    // The transport is internal, and pages get only a function of it.
    check(file === 'transport' || !new RegExp(`^ +(?:readonly )?${name}\\??[:(<]`, 'm').test(types), `${file}.ts shows ${name} to pages, but the bundles shorten it.`);
  }
}
