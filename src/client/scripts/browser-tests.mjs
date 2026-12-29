// Runs the browser tests in Playwright's image, so that the three browsers need no installation.
// Arguments go to Playwright: npm run test:browser -- --project=webkit
import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));
const { devDependencies } = JSON.parse(await readFile(`${root}package.json`, 'utf8'));
// npm prepends the package's .bin directory to PATH. Use a system installation only.
const docker = (process.platform === 'win32'
  ? ['C:/Program Files/Docker/Docker/resources/bin/docker.exe']
  : ['/usr/bin/docker', '/usr/local/bin/docker', '/Applications/Docker.app/Contents/Resources/bin/docker', '/opt/homebrew/bin/docker', '/snap/bin/docker']
).find(existsSync);
if (!docker) throw new Error('Install the Docker CLI in a system directory before running browser tests.');
const { status } = spawnSync(
  docker,
  [
    'run', '--rm', '--init', '--ipc=host', '--name', `pq-client-browser-${process.pid}`,
    '-v', `${root}:/client`, '-w', '/client',
    // The examples of the guides are tested too.
    '-v', `${root}../../docs/guides:/docs/guides:ro`,
    `mcr.microsoft.com/playwright:v${devDependencies['@playwright/test']}-noble`,
    'node', 'node_modules/@playwright/test/cli.js', 'test', ...process.argv.slice(2),
  ],
  { stdio: 'inherit' },
);
process.exitCode = status ?? 1;
