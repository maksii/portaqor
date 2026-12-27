// Starts the offline Power Pages and Dataverse environment: writes the sources, runs one Mirage process per organization,
// prepares the first visitors and then answers on the control address. The same file runs in the container and on the
// host. See ../README.md.
import { spawn } from 'node:child_process';
import { createPublicKey, generateKeyPairSync } from 'node:crypto';
import { once } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { claimPrefix, describe, local, portsOf } from './environment.mjs';
import { organizations, portals, signingKeys } from './model.mjs';
import { writePortal, writeSolution } from './sources.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const { values: args } = parseArgs({ options: {
  // The first digits of every port: 81 gives 8100 to 8132. Another value is another, independent environment.
  // "auto" takes a free one.
  ports: { type: 'string', default: process.env.SAMPLE_PORTS ?? '81' },
  organizations: { type: 'string', default: process.env.SAMPLE_ORGANIZATIONS ?? 'main,second' },
  work: { type: 'string', default: process.env.SAMPLE_WORK },
  paqvilo: { type: 'string', default: process.env.SAMPLE_PAQVILO ?? '/workspace/node_modules/paqvilo/bin/paqvilo.mjs' },
  // Portaqor's browser client: the built file, the folder that holds it, or the folder of its source.
  client: { type: 'string', default: process.env.SAMPLE_CLIENT ?? path.join(here, '../../../src/client') },
  // A page of your own, one HTML file, that every portal then has at /my-page. It is read at the start.
  page: { type: 'string', default: process.env.SAMPLE_PAGE },
  check: { type: 'boolean', default: false },
} });

// Mirage runs in the folder of its organization, so a relative path would mean another file there.
args.paqvilo = path.resolve(args.paqvilo);

if (args.check) {
  const answer = await fetch(local(portsOf(args.ports).control)).catch(() => null);
  process.exit(answer?.ok ? 0 : 1);
}

const claim = args.ports === 'auto' ? await claimPrefix() : null;
const prefix = claim?.prefix ?? args.ports;
const ports = portsOf(prefix, process.env.SAMPLE_DATAVERSE_PORT);
const work = path.resolve(args.work ?? path.join(here, '../../../.portaqor/environment', prefix));
const selected = args.organizations.split(',');
const backend = process.env.SAMPLE_BACKEND_URL || local(ports.backend);
const environment = describe(ports, selected, backend);
const withOwnKeys = selected.flatMap((key) => organizations[key].portals.map((portal) => [key, portal])).filter(([, portal]) => portals[portal].ownKeys);
const keyFile = (portal, name) => path.join(work, 'keys', `${portal}-${name}.pem`);
for (const [key, portal] of withOwnKeys) {
  environment.organizations[key].portals[portal].publicKeys = makeKeys(portal);
}
const client = readClient();
const page = args.page ? fs.readFileSync(args.page, 'utf8') : null;

function readClient() {
  const newest = (folder) => fs.readdirSync(folder)
    .filter((name) => /^portaqor-client-\d.*\.js$/.test(name) && !/\.(classic|browser)\.js$/.test(name))
    .sort().map((name) => path.join(folder, name)).at(-1);
  const isFolder = (name) => fs.statSync(name, { throwIfNoEntry: false })?.isDirectory();
  const file = [args.client, path.join(args.client, 'dist')].map((name) => (isFolder(name) ? newest(name) : name)).find((name) => name && fs.existsSync(name));
  if (file) return fs.readFileSync(file, 'utf8');
  console.warn(`There is no built browser client in ${args.client}. The pages Cases, Orders and Status will not work.`);
  return null;
}

/** The private keys of a portal are made at the first start and kept. Returns the public ones. */
function makeKeys(portal) {
  return Object.fromEntries(Object.keys(signingKeys).map((name) => {
    const file = keyFile(portal, name);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    if (!fs.existsSync(file))
      fs.writeFileSync(file, generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ type: 'pkcs8', format: 'pem' }), { mode: 0o600 });
    return [name, createPublicKey(fs.readFileSync(file)).export({ type: 'spki', format: 'pem' })];
  }));
}

/** Writes everything Mirage reads for one organization and returns the arguments that start it. */
function prepare(key) {
  const organization = organizations[key];
  const root = path.join(work, key);
  // Every start begins with the same state. Only the certificate authority and the signing keys of the portals stay, as
  // at a real portal, so clients keep trusting the one and pinning the others.
  const state = path.join(root, 'state');
  const kept = ['dataverse-ca.pem', 'implicit-grant'];
  for (const folder of [root, state])
    if (fs.existsSync(folder))
      for (const name of fs.readdirSync(folder))
        if (folder === root ? name !== 'state' : !kept.includes(name))
          fs.rmSync(path.join(folder, name), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  fs.mkdirSync(state, { recursive: true });
  writeSolution(path.join(root, 'solution'));

  for (const portal of organization.portals)
    writePortal(path.join(root, 'portals', portal), portal, {
      'Sample/BackendUrl': backend, 'Sample/SiteKey': portal,
      ...(portals[portal].contentPolicy ? { 'HTTP/Content-Security-Policy': portals[portal].contentPolicy(backend) } : {}),
      ...(portals[portal].ownKeys ? { 'CustomCertificates/ImplicitGrantflow': signingKeys.a } : {}),
    }, client, page);
  const observed = (portal) => ({
    // A real token's scp is the ID of the hosted portal, which is not the ID of the website row.
    portalId: portals[portal].hostedId,
    // What a site created since November 2025 sends when it has no policy of its own.
    defaultContentSecurityPolicy: 'platform',
    // A real portal writes its record filters some minutes after a permission or role changed. For the tests of that time.
    ...(portals[portal].authorization === 3 && process.env.SAMPLE_RECORD_FILTER_DELAY
      ? { recordFilterDelaySeconds: Number(process.env.SAMPLE_RECORD_FILTER_DELAY) } : {}),
  });
  const dataPacks = [{ id: 'sample', module: path.relative(root, path.join(here, 'pack.mjs')).replaceAll('\\', '/') }];
  const dataverse = {
    enabled: true, port: ports[key], tls: true, tlsPort: ports[`${key}Tls`], tds: { enabled: false, port: ports[`${key}Tds`] },
    tenantId: organization.tenantId, organizationId: organization.organizationId,
    uniqueName: organization.uniqueName, friendlyName: `Portaqor sample ${key}`,
    managedIdentity: { mode: 'imds' },
    managedIdentities: organization.identities.map(({ clientId, displayName, roles }) => ({ clientId, displayName, roles })),
    users: organization.staff.map(({ domainname, fullname, objectId, roles }) => ({ domainname, fullname, objectId, roles })),
    applications: organization.adminApp ? [{ ...organization.adminApp, roles: [],
      redirectUris: [`${backend}/admin/signin-oidc`, `${backend.replace('http:', 'https:')}/admin/signin-oidc`] }] : [],
  };
  const dataModel = (portal) => (portals[portal].dataModel === 'standard' ? { dataModel: 'standard' } : {});

  const ownKeys = (portal) => (portals[portal].ownKeys
    ? { implicitGrant: { signingKeys: Object.entries(signingKeys).map(([name, thumbprint]) => ({ privateKeyFile: keyFile(portal, name), thumbprint })) } }
    : {});
  const file = path.join(root, 'paqvilo.config.yml');
  fs.writeFileSync(file, `${JSON.stringify({
    defaultSite: organization.portals[0],
    sourceRoot: '.',
    sites: Object.fromEntries(organization.portals.map((portal) => [portal, {
      source: `portals/${portal}`,
      defaultEnv: 'local',
      environments: { local: local(ports[portal]) },
      mirage: { port: ports[portal], ...dataModel(portal), observed: observed(portal), ...ownKeys(portal) },
    }])),
    organizations: { [key]: {
      portals: organization.portals, stateFile: 'state/state.json', solutionRoots: ['solution'], dataPacks, preset: 'sample', dataverse,
    } },
  }, null, 2)}\n`);
  return ['--config', file, '--site', organization.portals[0]];
}

const children = new Map();
let stopping = false;
async function stop(code) {
  if (stopping) return;
  stopping = true;
  await end();
  process.exit(code);
}
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => stop(0));

function start(key) {
  const child = spawn(process.execPath, [args.paqvilo, 'mirage', 'serve', ...prepare(key), '--no-watch', '--json'], {
    // Without the input of this process: on Windows two processes that share an input pipe can block each other forever.
    cwd: path.join(work, key), stdio: ['ignore', 'inherit', 'inherit'], windowsHide: true,
    env: { ...process.env, SAMPLE_ORGANIZATION: key, SAMPLE_ADMIN_CLIENT_SECRET: process.env.SAMPLE_ADMIN_CLIENT_SECRET ?? 'invented-admin-secret' },
  });
  child.on('exit', (code) => {
    if (children.get(key) !== child) return; // ended by end()
    children.delete(key);
    console.error(`Mirage for "${key}" ended with ${code}.`);
    stop(1);
  });
  children.set(key, child);
}

/** Ends every Mirage process and waits for it. */
async function end() {
  const running = [...children.values()];
  children.clear();
  await Promise.all(running.map((child) => { child.kill('SIGTERM'); return once(child, 'exit'); }));
}

// ---------------------------------------------------------------- the control address

// environment.json appears when everything is ready, so a test can wait for the file.
fs.mkdirSync(work, { recursive: true });
const file = path.join(work, 'environment.json'), draft = path.join(work, 'environment.starting.json');
fs.rmSync(file, { force: true });
fs.writeFileSync(draft, `${JSON.stringify(environment, null, 2)}\n`);
process.env.SAMPLE_ENVIRONMENT = draft;
const { answerCommand, prepareVisitors, useSigningKey } = await import('../tools.mjs');
const { takeBaseline, restoreBaseline } = await import('./baseline.mjs');

let ready = false;
const baselines = new Map();
async function up() {
  ready = false;
  try {
    selected.forEach(start);
    await prepareVisitors();
    for (const key of selected) baselines.set(key, await takeBaseline(key));
  } catch (error) {
    console.error(error);
    await stop(1); // Mirage must not stay behind
  }
  ready = true;
  if (fs.existsSync(draft)) fs.renameSync(draft, file);
  console.log(JSON.stringify({ ready: true, environment: file, control: environment.control }));
}
const own = {
  restart: async () => { await end(); await up(); },
  reset: async () => {
    for (const key of selected) await restoreBaseline(key, baselines.get(key));
    for (const [, portal] of withOwnKeys) await useSigningKey(portal, 'a');
  },
};

const server = http.createServer(async (request, response) => {
  const answer = (status, value) => response.writeHead(status, { 'content-type': 'application/json' }).end(JSON.stringify(value ?? null));
  // A web page must not reach this: not through a name that points here, and not without the header, which a browser does
  // not send to another address before asking.
  if (request.headers.host !== new URL(environment.control).host) return answer(403, `Use ${environment.control}.`);
  if (request.method === 'GET') return answer(ready ? 200 : 503, environment);
  if (request.method !== 'POST' || !request.headers['x-sample']) return answer(403, 'Send POST with the header X-Sample.');
  if (!ready) return answer(503, 'Not ready.');
  let text = '';
  for await (const part of request) text += part;
  try { answer(200, await answerCommand(request.url.slice(1), text ? JSON.parse(text) : [], own)); }
  // fetch says only that it failed; the cause says why.
  catch (error) { answer(400, error.cause ? `${error.message}: ${error.cause.code ?? error.cause.message}` : error.message); }
});
await claim?.release();
server.listen(ports.control, process.env.SAMPLE_LISTEN ?? '127.0.0.1');
await once(server, 'listening');
await up();
