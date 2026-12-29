// Runs the built client in the real Safari of a Mac, against the same stand-in for a portal and Portaqor as the Playwright tests.
// Playwright cannot drive Safari, so this speaks WebDriver to Apple's safaridriver itself, with Node's own test runner and no package.
// Once on a Mac: sudo safaridriver --enable. Then: npm run build && npm run test:safari
// WEBDRIVER_URL names another WebDriver that already runs, to try this file without a Mac.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import net from 'node:net';
import { after, afterEach, before, beforeEach, test } from 'node:test';
import { setTimeout as sleep } from 'node:timers/promises';
import { ada, bram, fakePortaqor, problem } from '../testing/index.ts';
import { leavePage, shortReconnectDelays } from '../tests/browser-fixtures.ts';

const { version } = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));
const files = await Promise.all(
  [`portaqor-client-${version}.js`, `portaqor-client-${version}.classic.js`].map(async name => [
    `/${name}`,
    await readFile(new URL(`../dist/${name}`, import.meta.url), 'utf8'),
  ]),
);
const scope = { scopes: [{ name: 'case', key: ada }] };

/** Microsoft's default for sites created since November 2025, with the nonce of this page. */
const policy =
  "script-src 'self' content.powerapps.com content.powerapps.us content.appsplatform.us content.powerapps.cn 'nonce-abc'; style-src 'unsafe-inline' https:;";

// ---------------------------------------------------------------- WebDriver

let driver;
let session;
let address = process.env.WEBDRIVER_URL;

// Do not reuse an idle WebDriver socket across a long-running browser command.
const headers = { Connection: 'close' };

async function wire(method, path, body) {
  const signal = AbortSignal.timeout(90_000);
  try {
    const response = await fetch(address + path, { method, headers, body: body && JSON.stringify(body), signal });
    const { value } = await response.json();
    if (!response.ok) {
      throw new Error(`${method} WebDriver request: ${value?.error} ${value?.message}`);
    }
    return value;
  } finally {
    // A stalled local driver cannot navigate away or close its own session.
    if (signal.aborted && driver) driver.kill();
  }
}

const command = (method, path, body) => wire(method, `/session/${session}${path}`, body);

/** Runs a function in the page and returns its result. */
async function run(script, ...args) {
  const answer = await command('POST', '/execute/async', {
    script: `const done = arguments[arguments.length - 1];
      Promise.resolve().then(() => (${script})(...Array.prototype.slice.call(arguments, 0, -1)))
        .then(value => done({ value }), error => done({ error: String(error && error.stack || error) }));`,
    args,
  });
  if (answer.error) {
    throw new Error(answer.error);
  }
  return answer.value;
}

/** Waits until `read` gives the expected value. */
async function until(read, expected, timeout = 15_000) {
  for (const end = Date.now() + timeout; ; await sleep(100)) {
    const value = await read();
    try {
      assert.deepStrictEqual(value, expected);
      return;
    } catch (error) {
      if (Date.now() > end) {
        throw error;
      }
    }
  }
}

const log = () => run(() => window.log);
const followCase = () => run(topics => void globalThis.follow(topics), scope);

before(async () => {
  if (!address) {
    const port = await new Promise(done => {
      const server = net.createServer().listen(0, '127.0.0.1', () => {
        const { port } = server.address();
        server.close(() => done(port));
      });
    });
    driver = spawn('/usr/bin/safaridriver', ['-p', String(port)], { stdio: 'inherit' });
    address = `http://127.0.0.1:${port}`;
    for (let end = Date.now() + 20_000; !(await fetch(`${address}/status`, { headers }).catch(() => null)); await sleep(200)) {
      assert.ok(Date.now() < end && driver.exitCode === null, 'safaridriver does not answer.');
    }
  }
  const created = await wire('POST', '/session', { capabilities: { alwaysMatch: { browserName: 'safari' } } });
  session = created.sessionId;
  console.log(`Browser: ${created.capabilities.browserName} ${created.capabilities.browserVersion}`);
  if (!process.env.WEBDRIVER_URL) {
    assert.match(created.capabilities.browserName, /^safari$/i);
  }
  await command('POST', '/timeouts', { script: 60_000 });
});

after(async () => {
  try {
    if (session && !driver?.killed) {
      await command('DELETE', '');
    }
  } finally {
    driver?.kill();
  }
});

// ---------------------------------------------------------------- the portal

let fake;

beforeEach(async () => {
  assert.ok(!driver?.killed, 'Safari WebDriver stopped responding');
  fake = await fakePortaqor();
  for (const [path, text] of files) {
    fake.pages[path] = { headers: { 'Content-Type': 'text/javascript' }, text };
  }
});

afterEach(async () => {
  // Leaving the page closes its streams.
  if (!fake) return;
  const portal = fake;
  fake = undefined;
  await leavePage(() => driver?.killed ? Promise.resolve() : command('POST', '/url', { url: 'about:blank' }), portal);
});

/** Serves the HTML as a page of the portal and opens it. The page notes script errors and violations of the policy in `problems`. */
async function open(html, options = {}) {
  const path = options.address ?? '/page';
  const watch = `<script>
    window.problems = [];
    addEventListener('error', event => problems.push(String(event.message)));
    addEventListener('unhandledrejection', event => problems.push(String(event.reason)));
    document.addEventListener('securitypolicyviolation', event => problems.push(event.violatedDirective + ' ' + event.blockedURI));
  </script>`;
  fake.pages[path] = {
    headers: { 'Content-Type': 'text/html; charset=utf-8', 'Content-Security-Policy': options.policy ?? policy },
    text: `<!doctype html><title>Portal</title>${(watch + html)
      .replaceAll('<script', '<script nonce="abc"')
      .replaceAll('https://api.example.com', fake.apiUrl)}`,
  };
  await command('POST', '/url', { url: fake.portalUrl + path });
  // A module script runs after the parser. Every page sets one of the two when it is done.
  await until(() => run(() => Boolean(window.portaqor || window.client)), true);
}

const problems = () => run(() => window.problems);

const clientPage = (options = `clientId: 'portaqor'`) => `
  <script type="module">
    import * as Portaqor from '/portaqor-client-${version}.js';
    const portaqor = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', ${options} });
    const log = [];
    for (const name of ['signedout', 'otheruser', 'idle', 'active']) portaqor.addEventListener(name, () => log.push(name));
    const follow = topics => portaqor.follow(topics, {
      onReady: () => log.push('ready'), onReset: () => log.push('reset'), onMode: mode => log.push(mode),
      onChanged: ({ key }) => log.push('changed ' + key), onJob: job => log.push('job ' + job.state),
      onEnd: error => log.push('end ' + error.code),
    });
    Object.assign(window, { Portaqor, portaqor, log, follow });
  </script>`;

const code = () => run(() => window.portaqor.run('x').then(() => 'ok', error => error.code));

// ---------------------------------------------------------------- what the client does

// Register all tests synchronously. Awaiting a registration here would let the runner
// close the shared browser after the first test. The runner reports each result.
void test('the module runs under the default policy and leaves no trace of the token', async () => {
  fake.operations['case.update'] = call => ({ json: { title: call.json.title } });
  await open(clientPage(`clientId: 'portaqor', information: { page: '/cases', city: 'Köln' }`));
  const hostile = '<img src=x onerror=alert(1)>';
  assert.deepStrictEqual(await run(title => window.portaqor.run('case.update', { title }), hostile), { title: hostile });
  const [call] = fake.calls;
  assert.equal(call.headers['origin'], fake.portalUrl);
  assert.equal(call.headers['cookie'], undefined);
  const token = call.headers['authorization'].replace('Bearer ', '');
  const stored = await run(async () =>
    JSON.stringify([
      { ...localStorage }, { ...sessionStorage }, document.cookie, await indexedDB.databases(), await caches.keys(),
      history.state, location.href, document.documentElement.outerHTML, window.name,
    ]),
  );
  assert.ok(token.length > 100 && !stored.includes(token));
  assert.deepStrictEqual(await problems(), []);
});

void test('the classic script sets one global', async () => {
  fake.operations['x'] = () => ({ json: 1 });
  await open(`<script src="/portaqor-client-${version}.classic.js"></script>
    <script>window.client = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });</script>`);
  assert.equal(await run(() => window.client.run('x')), 1);
  assert.equal(await run(() => window.Portaqor.version), version);
  assert.deepStrictEqual(await problems(), []);
});

void test('a policy of the site with connect-src needs the address of Portaqor', async () => {
  fake.operations['x'] = () => ({ json: 1 });
  const restricted = connect => ({ policy: `script-src 'self' 'nonce-abc'; connect-src ${connect}` });
  await open(clientPage(), restricted(`'self' ${fake.apiUrl}`));
  assert.equal(await code(), 'ok');
  await open(clientPage(), restricted(`'self'`));
  assert.equal(await code(), 'network');
});

void test('both answers of a portal without a signed-in user are recognized', async () => {
  await open(clientPage());
  fake.user = null;
  assert.equal(await code(), 'sign_in');
  fake.pages['/SignIn'] = { headers: { 'Content-Type': 'text/html' }, text: '<h1>Sign in</h1>' };
  fake.tokenAnswer = () => ({ status: 302, headers: { Location: '/SignIn' } });
  assert.equal(await code(), 'sign_in');
  assert.ok(!fake.visits.includes('/SignIn'));
  assert.deepStrictEqual(fake.calls, []);
});

void test('a file is uploaded, and a download arrives as a file with its name', async () => {
  fake.operations['case.files.upload'] = () => ({ json: { id: 'f1' } });
  fake.operations['case.files.download'] = () => ({
    headers: { 'Content-Type': 'text/html', 'Content-Disposition': `attachment; filename*=UTF-8''%C3%BCber%2F1.html` },
    text: '<script>document.title = "taken over"</script>',
  });
  await open(clientPage());
  await run(id => window.portaqor.run('case.files.upload', { id }, { file: new File(['x'.repeat(100_000)], 'big.txt') }), ada);
  assert.deepStrictEqual(fake.calls[0].parts, ['input', 'file']);
  assert.deepStrictEqual(fake.calls[0].json, { id: ada });
  assert.equal(fake.calls[0].body.match(/x{1000}/g).length, 100);
  const saved = await run(async () => {
    const file = await window.portaqor.download('case.files.download', {});
    return { name: file.name, start: (await file.text()).slice(0, 8), title: document.title };
  });
  assert.deepStrictEqual(saved, { name: 'über_1.html', start: '<script>', title: 'Portal' });
});

void test('a stream delivers at once and continues after every kind of end', async () => {
  await open(clientPage());
  await run(shortReconnectDelays);
  await followCase();
  await until(log, ['live', 'ready']);
  let count = 0;
  for (const end of ['time', 'closed', 'dropped']) {
    const stream = fake.lastStream;
    stream.send('changed', { scope: 'case', key: ada }, `p${++count}`);
    await until(async () => (await log()).filter(line => line.startsWith('changed')).length, count);
    if (end === 'dropped') {
      stream.drop();
    } else {
      stream.end(end === 'time' ? 'time' : undefined);
    }
    await until(() => fake.streams.length, count + 1);
    assert.equal(fake.lastStream.call.json.after, `p${count}`);
  }
  assert.equal((await log()).filter(line => line === 'ready').length, 1);
  assert.deepStrictEqual(await problems(), []);
});

void test('closing a subscription closes the connection', async () => {
  await open(clientPage());
  await run(topics => void (window.subscription = window.follow(topics)), scope);
  await until(log, ['live', 'ready']);
  await run(() => window.subscription.close());
  await until(() => fake.lastStream.closed, true);
});

void test('a proxy that holds the stream back: the page asks every 5 seconds', async () => {
  fake.onStream = () => {};
  fake.onPoll = call => ({
    json: {
      events: call.json.after === null ? [] : [{ id: '3', event: 'changed', data: { scope: 'case', key: ada } }],
      position: '3', reset: null, refused: [],
    },
  });
  await open(clientPage());
  await followCase();
  await until(log, ['polling', 'ready'], 20_000);
  await until(async () => (await log()).includes(`changed ${ada}`), true);
});

void test('a hidden tab closes its stream after 30 seconds and continues when it is shown', async () => {
  const show = state =>
    run(value => {
      Object.defineProperty(document, 'visibilityState', { value, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    }, state);
  await open(clientPage());
  await followCase();
  await until(log, ['live', 'ready']);
  await show('hidden');
  await until(() => fake.lastStream.closed, true, 45_000);
  await show('visible');
  await until(() => fake.streams.length, 2);
  await until(log, ['live', 'ready', 'paused', 'live', 'reset']);
  assert.equal(fake.lastStream.call.json.after, '1');
});

void test('a second tab with another user stops the first one', async () => {
  fake.operations['x'] = () => ({ json: 1 });
  await open(clientPage());
  await followCase();
  await until(log, ['live', 'ready']);
  const firstStream = fake.lastStream;
  const first = await command('GET', '/window');
  const { handle: second } = await command('POST', '/window/new', { type: 'tab' });
  try {
    await command('POST', '/window', { handle: second });
    fake.user = bram;
    await open(clientPage());
    assert.equal(await code(), 'ok');
    await command('POST', '/window', { handle: first });
    await until(log, ['live', 'ready', 'paused', 'end other_user', 'otheruser']);
    await until(() => firstStream.closed, true);
    assert.equal(await code(), 'other_user');
  } finally {
    await command('POST', '/window', { handle: second });
    await command('DELETE', '/window');
    await command('POST', '/window', { handle: first });
  }
});

void test('tokens of one second never lead to a refused call', async () => {
  fake.lifetime = 1;
  fake.operations['x'] = () => ({ json: 1 });
  await open(clientPage());
  await run(async () => {
    for (let end = Date.now() + 5_000; Date.now() < end; await new Promise(done => setTimeout(done, 50))) {
      await window.portaqor.run('x');
    }
  });
  assert.equal(fake.refusedTokens, 0);
  assert.ok(fake.tokenRequests.length > 5);
});

void test('errors arrive with their details across origins', async () => {
  fake.operations['x'] = () => problem(429, 'limited', {}, { 'Retry-After': '9' });
  await open(clientPage());
  const error = await run(() =>
    window.portaqor.run('x').catch(e => ({
      code: e.code, status: e.status, retryAfter: e.retryAfter, reference: e.reference, is: e instanceof window.Portaqor.PortaqorError,
    })),
  );
  assert.deepStrictEqual(error, { is: true, code: 'limited', status: 429, retryAfter: 9, reference: '7KQ2-M4XD' });
});

void test('a visitor follows a job with its key', async () => {
  await open(clientPage(''));
  await run(() =>
    void window.portaqor.startJob('case.report', {}).then(async job => {
      window.key = job.key;
      window.end = await job.finished();
    }),
  );
  await until(() => fake.streams.length, 1);
  const [id] = [...fake.jobs.keys()];
  fake.jobs.set(id, { id, type: 'case.report', state: 'succeeded', version: 2, result: { pages: 3 } });
  fake.lastStream.send('job', { id, state: 'succeeded', version: 2 }, '2');
  await until(() => run(() => window.end?.result ?? null), { pages: 3 });
  assert.equal(fake.lastStream.call.headers['portaqor-job-key'], await run(() => window.key));
  assert.deepStrictEqual(fake.tokenRequests, []);
});
