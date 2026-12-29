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

// Publish the module namespace directly, without a CommonJS wrapper or a second list of exports.
// Skip initialization on a repeat load. Check the property first so a page-owned getter is never invoked.
function classic(entry, global) {
  return {
    stdin: {
      contents: `import * as api from './src/${entry}.ts'; globalThis.${global} = api;`,
      resolveDir: root,
      sourcefile: entry === 'index' ? 'classic.js' : 'browser.classic.js',
    },
    banner: { js: `${banner}\n;(()=>{"use strict";if("${global}" in globalThis||typeof ${global}!=="undefined")return;` },
    footer: { js: '})();' },
  };
}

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

async function bundle(entry, global, format, name, budget) {
  const { metafile } = await build({
    ...(format === 'iife' ? classic(entry, global) : { entryPoints: [`${root}src/${entry}.ts`], banner: { js: banner } }),
    outfile: `${root}dist/${name}`,
    bundle: true,
    metafile: true,
    plugins: [timings],
    minify: true,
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
  return Object.keys(metafile.inputs);
}

check(exports['.'].default === `./dist/${base}.js`, 'package.json does not point to the client.');
check(exports['./browser'].default === `./dist/${base}.browser.js`, 'package.json does not point to the browser helpers.');
check(jsdelivr === `./dist/${base}.classic.js`, 'The CDN default must be the classic client.');
check(dependencies === undefined, 'The client must not have dependencies.');

for (const format of ['esm', 'iife']) {
  const suffix = format === 'esm' ? '.js' : '.classic.js';
  const core = await bundle('index', 'Portaqor', format, base + suffix, 15 * 1024);
  const helpers = await bundle('browser', 'PortaqorBrowser', format, base + '.browser' + suffix, 3 * 1024);
  // The helpers receive the page's client. They must never ship another copy, even in a worker.
  for (const file of helpers) check(!core.includes(file), `The browser helpers and client both include ${file}.`);
}

execFileSync(process.execPath, [`${root}node_modules/typescript/bin/tsc`, '-p', `${root}tsconfig.types.json`], { stdio: 'inherit' });
