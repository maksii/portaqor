// Browser tests of the sample pages: the complete system of deploy/compose.yml, with the browsers in its network, so that 127.0.0.1
// means the portals for them as it does for a person at the machine.
//   node tests/browser/run.mjs [arguments of "playwright test", such as --grep polling]
// It needs Docker, the image pq-paqvilo:1.0.0-local and "npm ci" in src/client. SAMPLE_PORTS picks the first digits of the ports,
// PORTAQOR_TESTS_FIRST_PORTS says where the search for free ones begins, so that two runs that start together take different ones,
// PORTAQOR_PACKAGES a folder with the NuGet packages of the lock files, PORTAQOR_TESTS_AXE a folder with axe.min.js for the
// accessibility scan, and PORTAQOR_TESTS_KEEP=1 leaves the system running after the tests.
// Chrome and Edge run when their image exists, which branded.Dockerfile builds.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createHash, randomBytes } from 'node:crypto';
import net from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '../..');
const playwright = path.join(root, 'src/client/node_modules/@playwright/test');
if (!existsSync(playwright)) fail('Run "npm ci" in src/client first. These tests use the Playwright that is locked there.');
const version = JSON.parse(readFileSync(path.join(playwright, 'package.json'), 'utf8')).version;
const branded = process.env.PORTAQOR_BRANDED_IMAGE ?? `pq-browser-branded:${version}`;
const image = process.env.PORTAQOR_SAMPLE_IMAGE ?? 'pq-browser-sample:local';
const keep = process.env.PORTAQOR_TESTS_KEEP === '1';

function fail(message) {
  console.error(message);
  process.exit(1);
}

/** The offsets of samples/environment and of tests/browser/compose.yml. */
const PORTS = [0, 1, 2, 3, 5, 10, 11, 21, 30, 40, 41, 88];
const isFree = (port) => new Promise((resolve) => {
  const server = net.createServer().once('error', () => resolve(false)).listen(port, '127.0.0.1', () => server.close(() => resolve(true)));
});
async function prefix() {
  if (process.env.SAMPLE_PORTS) return process.env.SAMPLE_PORTS;
  for (let candidate = Number(process.env.PORTAQOR_TESTS_FIRST_PORTS ?? 86); candidate < 100; candidate++)
    if ((await Promise.all(PORTS.map((offset) => isFree(candidate * 100 + offset)))).every(Boolean)) return String(candidate);
  return fail('No free ports up to 9999.');
}

const ports = await prefix();
const project = `pq-browser-${process.pid}`;
const temporary = [];
const flowKey = randomBytes(32).toString('hex');
const env = {
  ...process.env, SAMPLE_PORTS: ports, PLAYWRIGHT_VERSION: version, PORTAQOR_SAMPLE_IMAGE: image, PORTAQOR_BRANDED_IMAGE: branded,
  // Bake would ask for the context of each build, also of those that this run does not need.
  COMPOSE_BAKE: 'false',
  Portaqor__Callers__flow__KeyHashes__0: 'sha256:' + createHash('sha256').update(flowKey).digest('hex'),
};
// One image for both instances, built once. The packages of the lock files keep the build away from nuget.org.
if (!env.PORTAQOR_PACKAGES) {
  const folder = mkdtempSync(path.join(tmpdir(), 'pq-packages-'));
  temporary.push(folder);
  const made = spawnSync('dotnet', ['run', '--project', path.join(root, 'eng/Release'), '-c', 'Release', '--', 'locked-packages', folder], { cwd: root, stdio: 'inherit' });
  if (made.status === 0) env.PORTAQOR_PACKAGES = folder;
}

const withBranded = spawnSync('docker', ['image', 'inspect', branded], { stdio: 'ignore' }).status === 0;
if (!withBranded)
  console.log(`NOT CHECKED Chrome and Edge: there is no image ${branded}. Build it with: docker build -t ${branded} -f tests/browser/branded.Dockerfile tests/browser`);
if (!process.env.PORTAQOR_TESTS_AXE) console.log('NOT CHECKED accessibility of the sample pages: set PORTAQOR_TESTS_AXE to a folder with axe.min.js.');

const compose = ['compose', '-p', project, '-f', path.join(root, 'deploy/compose.yml'), '-f', path.join(here, 'compose.yml'),
  ...(withBranded ? ['--profile', 'branded'] : [])];
let ended = false;
function down() {
  if (ended) return;
  ended = true;
  if (keep) console.log(`The system keeps running: docker ${compose.join(' ')} down -v`);
  else {
    // --rmi local: the image of the service "client" is named after this run and would stay for ever.
    spawnSync('docker', [...compose, 'down', '-v', '--remove-orphans', '--rmi', 'local'], { env, stdio: 'ignore' });
    if (!process.env.PORTAQOR_SAMPLE_IMAGE) spawnSync('docker', ['image', 'rm', image], { stdio: 'ignore' });
  }
  for (const folder of temporary) rmSync(folder, { recursive: true, force: true });
}
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => { down(); process.exit(1); });

let status = 1;
try {
  const started = spawnSync('docker', [...compose, 'up', '-d', '--wait'], { env, stdio: 'inherit' });
  if (started.status === 0) {
    status = await new Promise((resolve) => {
      spawn(process.execPath, [path.join(playwright, 'cli.js'), 'test', '-c', path.join(here, 'playwright.config.mjs'), ...process.argv.slice(2)], {
        cwd: root, stdio: 'inherit',
        env: { ...env, PQ_FLOW_KEY: flowKey, PQ_COMPOSE: JSON.stringify(compose), PORTAQOR_TESTS_BRANDED: withBranded ? '1' : '' },
      }).on('exit', (code) => resolve(code ?? 1));
    });
  }
  if (status !== 0) {
    const logs = path.join(root, 'artifacts/browser');
    mkdirSync(logs, { recursive: true });
    const collected = spawnSync('docker', [...compose, 'logs', '--no-color'], { env, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 });
    const file = path.join(logs, `compose-${ports}.log`);
    writeFileSync(file, collected.stdout ?? '');
    console.log(`The logs of the system are in ${path.relative(root, file)}.`);
  }
} finally {
  down();
}
process.exitCode = status;
