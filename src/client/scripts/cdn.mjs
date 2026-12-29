// The CDN serves a Git commit. Keep these six public files reproducible from the same
// sources as the package, without distributing source maps or requiring npm publication.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const client = join(root, 'src/client');
const folder = join(root, 'cdn');
const files = {
  'client.classic.js': '.classic.js',
  'browser.classic.js': '.browser.classic.js',
  'client.js': '.js',
  'browser.js': '.browser.js',
  'core.classic.js': '.core.classic.js',
  'core.js': '.core.js',
};
const git = (...args) => execFileSync(process.platform === 'win32' ? 'C:/Program Files/Git/cmd/git.exe' : '/usr/bin/git', args, { cwd: root });
const integrity = bytes => 'sha384-' + createHash('sha384').update(bytes).digest('base64');

function synchronize(write) {
  const { version } = JSON.parse(readFileSync(join(client, 'package.json'), 'utf8'));
  const output = {};
  const hashes = {};
  for (const [file, suffix] of Object.entries(files)) {
    const name = `portaqor-client-${version}${suffix}`;
    // The files for a portal. The CDN does not host maps either.
    output[file] = readFileSync(join(client, 'dist/web', name), 'utf8');
    if (output[file].includes('sourceMappingURL')) throw new Error(`Unexpected source map in ${name}`);
    hashes[file] = integrity(output[file]);
  }
  output['integrity.json'] = JSON.stringify({ version, files: hashes }, null, 2) + '\n';
  if (write) mkdirSync(folder, { recursive: true });
  for (const [file, content] of Object.entries(output)) {
    const path = join(folder, file);
    if (write) writeFileSync(path, content);
    else if (!readFileSync(path).equals(Buffer.from(content))) {
      throw new Error(`cdn/${file} differs from the client build. Run node scripts/cdn.mjs --write in src/client and commit the files.`);
    }
  }
}

function snippets() {
  const commit = git('rev-parse', 'HEAD').toString().trim();
  const base = `https://cdn.jsdelivr.net/gh/maksii/portaqor@${commit}/cdn/`;
  // Read the committed bytes, even on a developer's dirty working tree.
  const committed = name => git('show', `${commit}:cdn/${name}`);
  const manifest = JSON.parse(committed('integrity.json'));
  const tags = [];
  for (const name of Object.keys(files)) {
    const hash = integrity(committed(name));
    if (hash !== manifest.files[name]) throw new Error(`Integrity mismatch for ${name}`);
    const url = base + name;
    tags.push(name.endsWith('.classic.js')
      ? `<script defer src="${url}" integrity="${hash}" crossorigin="anonymous"></script>`
      : `<link rel="modulepreload" href="${url}" integrity="${hash}" crossorigin="anonymous">`);
  }
  console.log('<!-- Classic scripts. The second is optional. -->');
  console.log(tags.slice(0, 2).join('\n'));
  console.log('<!-- Or preload the modules you import using these same URLs. -->');
  console.log(tags.slice(2, 4).join('\n'));
  console.log('<!-- Alternatively use just the core client. Choose classic or module. -->');
  console.log(tags.slice(4).join('\n'));
}

switch (process.argv[2]) {
  case '--write': synchronize(true); break;
  case '--check': synchronize(false); break;
  case '--html': snippets(); break;
  default: throw new Error('Use --check, --write or --html.');
}
