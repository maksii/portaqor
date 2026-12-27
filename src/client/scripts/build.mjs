// Builds the module, the classic script and the type declarations, and checks what a portal needs from them.
import { execFileSync } from 'node:child_process';
import { readFile, rm } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { build } from 'esbuild';
import { times } from '../src/time.ts';

const root = fileURLToPath(new URL('..', import.meta.url));
const budget = 15 * 1024;
const { version, exports, dependencies } = JSON.parse(await readFile(`${root}package.json`, 'utf8'));
const licence = await readFile(`${root}LICENSE`, 'utf8');
const banner = `/*!\n * @portaqor/client ${version}\n *\n${licence.trim().replaceAll(/^/gm, ' * ').replaceAll(/ +$/gm, '')}\n */`;
// Publish the module namespace directly, without a CommonJS wrapper or a second list of exports.
// Skip initialization on a repeat load. Check the property first so a page-owned getter is never invoked.
const classic = {
  stdin: { contents: "import * as api from './src/index.ts'; globalThis.Portaqor = api;", resolveDir: root, sourcefile: 'classic.js' },
  banner: { js: `${banner}\n;(()=>{"use strict";if("Portaqor" in globalThis||typeof Portaqor!=="undefined")return;` },
  footer: { js: '})();' },
};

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

const names = { esm: `portaqor-client-${version}.js`, iife: `portaqor-client-${version}.classic.js` };
for (const [format, name] of Object.entries(names)) {
  await build({
    ...(format === 'iife' ? classic : { entryPoints: [`${root}src/index.ts`], banner: { js: banner } }),
    outfile: `${root}dist/${name}`,
    bundle: true,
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
  check(text.includes(`"${version}"`), 'src/version.ts and package.json name different versions.');
  check(!/\beval\(|new Function|innerHTML|outerHTML|insertAdjacentHTML|document\.write|localStorage|sessionStorage|indexedDB|document\.cookie/.test(text),
    `${name} uses something that is not allowed in a portal page.`);
  console.log(`${name}: ${text.length} bytes, ${size} after gzip`);
}

check(exports['.'].default === `./dist/${names.esm}`, 'package.json does not point to the built file.');
check(dependencies === undefined, 'The client must not have dependencies.');

execFileSync(process.execPath, [`${root}node_modules/typescript/bin/tsc`, '-p', `${root}tsconfig.types.json`], { stdio: 'inherit' });
