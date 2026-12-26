// Uses every feature of the sample against the system of deploy/compose.yml, from a container that shares the network of its hosts: the offline
// variant has no way in and no way out. Started by ComposeTests.cs. "node drive.mjs all" runs everything, "node drive.mjs call" one signed-in call,
// "node drive.mjs applications" what needs the sign-in of both applications, "node drive.mjs crowd" what the proxy of one host must bear, "node drive.mjs tabs" many tabs of one browser.
// SAMPLE_PORTS, SAMPLE_ENVIRONMENT and NODE_EXTRA_CA_CERTS say where the environment is and whom to trust.
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import http2 from 'node:http2';
import https from 'node:https';
import tls from 'node:tls';
import { dataverse, environment, portalToken } from '/sample/tools.mjs';

// Another address, such as a proxy with TLS in front of the host.
const backend = process.env.SAMPLE_BACKEND || environment.backend;
const origins = Object.fromEntries(Object.values(environment.organizations).flatMap((organization) => Object.entries(organization.portals))
  .map(([name, portal]) => [name, new URL(portal.origin).origin]));
const pages = { ada: 'customers', bram: 'customers', petra: 'partners', ada2: 'field' };

const passed = (name) => console.log(`ok ${name}`);

async function until(what, check, seconds = 90) {
  let last;
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await new Promise((resolve) => setTimeout(resolve, 200))) {
    try {
      const result = await check();
      if (result) return result;
    } catch (error) { last = error; }
  }
  throw new Error(`Not ${what} after ${seconds} seconds.${last ? ` ${last.stack}` : ''}`);
}

const headersOf = async (contact, portal, more = {}) => ({
  origin: origins[portal], 'portaqor-client': '1.0.0',
  ...(contact ? { authorization: `Bearer ${await portalToken(contact, portal)}` } : {}), ...more,
});

const key = (contact) => contact ? crypto.randomUUID().replaceAll('-', '') : crypto.randomBytes(32).toString('base64url');

async function answerOf(response) {
  const text = await response.text();
  const type = response.headers.get('content-type') ?? '';
  return { status: response.status, text, body: type.includes('json') ? JSON.parse(text) : null };
}

async function run(contact, operation, input, portal = pages[contact]) {
  return answerOf(await fetch(`${backend}/v1/${portal}/operations/${operation}`, {
    method: 'POST', headers: await headersOf(contact, portal, { 'content-type': 'application/json', 'idempotency-key': key(contact) }),
    body: JSON.stringify(input),
  }));
}

async function ok(contact, operation, input, portal) {
  const answer = await run(contact, operation, input, portal);
  assert.equal(answer.status, 200, `${operation}: ${answer.status} ${answer.text}`);
  return answer.body ?? answer.text;
}

async function startJob(contact, job, input, { portal = pages[contact], file, idempotencyKey = key(contact) } = {}) {
  const headers = await headersOf(contact, portal, { 'idempotency-key': idempotencyKey });
  let body = JSON.stringify(input);
  if (file) {
    body = new FormData();
    body.append('input', new Blob([JSON.stringify(input)], { type: 'application/json' }));
    body.append('file', new Blob([file.content]), file.name);
  } else headers['content-type'] = 'application/json';
  const answer = await answerOf(await fetch(`${backend}/v1/${portal}/jobs/${job}`, { method: 'POST', headers, body }));
  assert.equal(answer.status, 202, `${job}: ${answer.status} ${answer.text}`);
  return answer.body.id;
}

async function jobIs(contact, portal, id, state, visitorKey) {
  return until(`job ${id} ${state}`, async () => {
    const answer = await answerOf(await fetch(`${backend}/v1/${portal}/jobs/${id}`, {
      headers: await headersOf(contact, portal, visitorKey ? { 'portaqor-job-key': visitorKey } : {}),
    }));
    assert.equal(answer.status, 200, answer.text);
    assert.notEqual(answer.body.state, 'failed', answer.text);
    return answer.body.state === state ? answer.body : null;
  });
}

/** The live stream as a page opens it, with server-sent events through the proxy. */
async function live(contact, follow, portal = pages[contact]) {
  const stop = new AbortController();
  const response = await fetch(`${backend}/v1/${portal}/events`, {
    method: 'POST', signal: stop.signal,
    headers: await headersOf(contact, portal, { 'content-type': 'application/json', accept: 'text/event-stream' }),
    body: JSON.stringify({ jobs: [], scopes: [], after: null, ...follow }),
  });
  assert.equal(response.status, 200, `events: ${response.status}`);
  const events = [];
  (async () => {
    let buffer = '';
    for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
      buffer += chunk;
      for (let end; (end = buffer.indexOf('\n\n')) >= 0; buffer = buffer.slice(end + 2)) {
        const lines = Object.fromEntries(buffer.slice(0, end).split('\n').filter((line) => !line.startsWith(':')).map((line) => {
          const colon = line.indexOf(':');
          return [line.slice(0, colon), line.slice(colon + 1).trim()];
        }));
        if (lines.event) events.push({ event: lines.event, data: JSON.parse(lines.data) });
      }
    }
  })().catch(() => {});
  const shows = (what, match) => until(`an event: ${what}`, () => events.find(match), 30);
  await shows('ready', (entry) => entry.event === 'ready');
  return { events, shows, close: () => stop.abort() };
}

// ---------------------------------------------------------------- the features

async function signedInCall() {
  const list = await ok('ada', 'case.list', {});
  assert.deepEqual(list.items.map((item) => item.smp_number).sort().slice(0, 3), ['C-1001', 'C-1002', 'C-1007']);
  return list.items.find((item) => item.smp_number === 'C-1001');
}

async function operationsAndLiveUpdates() {
  const first = await signedInCall();
  passed('operations: a list of the rows of a contact');
  const id = first.smp_caseid;
  const page = await live('ada', { scopes: [{ name: 'case', key: id }] });

  const read = await ok('ada', 'case.read', { id });
  await ok('ada', 'case.update', { caseId: id, title: 'Pump does not start', description: 'Changed by the drive', version: read['@version'] });
  await page.shows('the change of the page', (entry) => entry.event === 'changed' && entry.data.key === id);
  passed('operations: a change with a version, seen on the live stream');

  // Staff change the row in Dataverse, whose webhook tells the host.
  page.events.length = 0;
  const staff = await dataverse('setup', `smp_cases(${id})`, { method: 'PATCH', body: { smp_title: 'Pump does not start at all' }, headers: { 'if-match': '*' } });
  assert.equal(staff.status, 204, `PATCH: ${staff.status}`);
  await page.shows('the change of staff', (entry) => entry.event === 'changed' && entry.data.key === id);
  passed('webhooks of Dataverse reach open pages');

  await ok('ada', 'case.comment', { caseId: id, text: 'Is anybody there?' });
  const comments = await ok('ada', 'case.comments', { caseId: id });
  assert.ok(comments.items.some((comment) => comment.smp_text === 'Is anybody there?'));
  passed('comments');
  page.close();

  // The webhooks that Portaqor sends to the other system. Each instance keeps what it received.
  await until('the webhook at the ERP system', async () => (await erpReceived()).some((call) => call.startsWith('webhook ') && call.includes(id)));
  passed('a signed webhook to the ERP system');
}

async function erpReceived() {
  const calls = [];
  for (const port of [9001, 9002]) {
    const response = await fetch(`http://127.0.0.1:${port}/fake-erp/received`, { headers: { 'x-api-key': 'invented-erp-key-for-the-fake-system' } });
    assert.equal(response.status, 200);
    calls.push(...await response.json());
  }
  return calls;
}

async function files() {
  const { id } = await ok('ada', 'case.create', { title: 'A case with a file', description: '' });
  const form = new FormData();
  form.append('input', new Blob([JSON.stringify({ recordId: id })], { type: 'application/json' }));
  form.append('file', new Blob(['the pump is broken']), 'pump.txt');
  const uploaded = await answerOf(await fetch(`${backend}/v1/customers/operations/case.files.upload`, {
    method: 'POST', headers: await headersOf('ada', 'customers', { 'idempotency-key': key('ada') }), body: form,
  }));
  assert.equal(uploaded.status, 200, uploaded.text);
  const { items: [file] } = await ok('ada', 'case.files.list', { recordId: id });
  const download = await run('ada', 'case.files.download', { recordId: id, fileId: file.id });
  assert.equal(download.text, 'the pump is broken');
  await ok('ada', 'case.files.delete', { recordId: id, fileId: file.id });
  passed('files pass through: upload, list, download, delete');
}

// Far above the 3 MB of the files of a case, and above what a proxy or a web server takes unasked. The page must be able to read the refusal, so
// the proxy passes on the answer of the product, with its header for the origin.
async function oversized() {
  for (const megabytes of [29, 40, 100]) {
    const form = new FormData();
    form.append('input', new Blob([JSON.stringify({ recordId: crypto.randomUUID() })], { type: 'application/json' }));
    form.append('file', new Blob([Buffer.alloc(megabytes * 1024 * 1024, 'x')]), 'large.txt');
    const response = await fetch(`${backend}/v1/customers/operations/case.files.upload`, {
      method: 'POST', headers: await headersOf('ada', 'customers', { 'idempotency-key': key('ada') }), body: form,
    });
    assert.equal(response.headers.get('access-control-allow-origin'), origins.customers, `${megabytes} MB: ${response.status}`);
    const answer = await answerOf(response);
    assert.deepEqual([answer.status, answer.body?.code], [413, 'too_large'], `${megabytes} MB: ${answer.text}`);
  }
  passed('a file that is far too large is answered through the proxy');
}

async function publicForm() {
  const question = { caseNumber: 'C-1001', postcode: '90101', captcha: 'person' };
  const status = await ok(null, 'case.status', question, 'customers');
  assert.ok(status.smp_title);
  assert.equal((await run(null, 'case.status', { ...question, captcha: 'robot' }, 'customers')).status, 403);
  const idempotencyKey = key(null);
  const id = await startJob(null, 'case.report', question, { portal: 'customers', idempotencyKey });
  const done = await jobIs(null, 'customers', id, 'succeeded', idempotencyKey);
  assert.equal(done.result.smp_title, status.smp_title);
  passed('public operation and job of a visitor, with the check of a person');
}

async function fileImport() {
  const { items: accounts } = await ok('ada', 'account.list', {});
  const account = accounts.find((entry) => entry.name.includes('North')).accountid;
  const content = Array.from({ length: 25 }, (_, index) => `SO-${7000 + index};${index + 1}.50`).join('\n');
  const id = await startJob('ada', 'orders.import', { accountId: account, dryRun: false }, { file: { name: 'orders.csv', content } });
  await jobIs('ada', 'customers', id, 'waiting');
  const progress = await live('ada', { jobs: [id] });
  const approval = await answerOf(await fetch(`${backend}/v1/customers/jobs/${id}/input`, {
    method: 'POST', headers: await headersOf('bram', 'customers', { 'content-type': 'application/json', 'idempotency-key': key('bram') }),
    body: JSON.stringify({ name: 'approval', value: { accepted: true } }),
  }));
  assert.equal(approval.status, 202, approval.text);
  await progress.shows('the end of the import', (entry) => entry.event === 'job' && entry.data.state === 'succeeded');
  progress.close();
  const done = await jobIs('ada', 'customers', id, 'succeeded');
  assert.deepEqual([done.result.imported, done.result.rejected], [25, 0]);
  passed('import of a file with approval of another person, shown on the live stream');

  // The ERP system hears of each step, and releases the price of an order, which Portaqor asks it for.
  await until('the calls of the import at the ERP system', async () => (await erpReceived()).some((call) => call.startsWith('import ')));
  const rows = await (await dataverse('setup', "smp_orders?$select=smp_number&$filter=smp_number eq 'SO-7000'")).json();
  const price = await ok('ada', 'order.price', { orderId: rows.value[0].smp_orderid });
  assert.ok(price.amount > 0);
  passed('calls of a named service, and a custom rule that asks it');

  // The ERP system calls, signed by the rules of Standard Webhooks.
  const body = JSON.stringify({ number: 'SO-7000', on: new Date().toISOString() });
  const [webhookId, time] = [`drive-${crypto.randomUUID()}`, String(Math.floor(Date.now() / 1000))];
  const secret = Buffer.from('aW52ZW50ZWQtaW5ib3VuZC1lcnAtc2VjcmV0LWZvci10ZXN0cw==', 'base64');
  const signature = crypto.createHmac('sha256', secret).update(`${webhookId}.${time}.${body}`).digest('base64');
  const incoming = await fetch(`${backend}/v1/hooks/erp/order.shipped`, {
    method: 'POST', body, headers: { 'content-type': 'application/json', 'webhook-id': webhookId, 'webhook-timestamp': time, 'webhook-signature': `v1,${signature}` },
  });
  assert.equal(incoming.status, 202, await incoming.text());
  await until('the order shipped', async () => (await (await dataverse('setup', `smp_orders(${rows.value[0].smp_orderid})?$select=smp_status`)).json()).smp_status === 192350001);
  passed('a signed call of another system');
}

async function otherPortals() {
  const desk = await ok('petra', 'desk.cases', {});
  assert.ok(desk.items.length > 3);
  passed('access path over a custom table');

  // The second organization: its own Dataverse, keys and webhooks.
  const list = await ok('ada2', 'case.list', {});
  const id = list.items[0].smp_caseid;
  const page = await live('ada2', { scopes: [{ name: 'case', key: id }] });
  const patch = await dataverse('setup', `smp_cases(${id})`, { method: 'PATCH', body: { smp_title: 'Seen in the field' }, headers: { 'if-match': '*' }, organization: 'second' });
  assert.equal(patch.status, 204, `PATCH: ${patch.status}`);
  await page.shows('the change in the second organization', (entry) => entry.event === 'changed' && entry.data.key === id);
  page.close();
  passed('portal of the second organization');
}

async function staffPage() {
  const jar = new Map();
  const send = async (url, options = {}) => {
    const response = await fetch(url, { redirect: 'manual', ...options, headers: { ...options.headers, cookie: [...jar].map(([name, value]) => `${name}=${value}`).join('; ') } });
    for (const cookie of response.headers.getSetCookie()) {
      const [pair] = cookie.split(';');
      jar.set(pair.slice(0, pair.indexOf('=')), pair.slice(pair.indexOf('=') + 1));
    }
    return response;
  };
  // /admin sends to the sign-in of the host, which sends to the authority.
  let challenge = await send(`${backend}/admin`);
  let authorize = new URL(challenge.headers.get('location'), backend);
  for (let hops = 0; hops < 3 && authorize.origin === new URL(backend).origin; hops++) {
    challenge = await send(authorize);
    authorize = new URL(challenge.headers.get('location'), backend);
  }
  assert.equal(authorize.protocol, 'https:', `sign-in goes to ${authorize.href}`);
  const sana = environment.organizations.main.staff.admin;
  const answer = await fetch(`${authorize.origin}${authorize.pathname}`, {
    redirect: 'manual', method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded', origin: authorize.origin },
    body: new URLSearchParams([...authorize.searchParams, ['oid', sana]]),
  });
  // The authority sends the browser back with the code, in the address as asked for.
  assert.equal(answer.status, 302, `the authority answered ${answer.status}: ${(await answer.text()).slice(0, 600)}`);
  const back = new URL(answer.headers.get('location'));
  assert.equal(back.origin + back.pathname, `${backend}/admin/signin-oidc`);
  const callback = await send(back);
  assert.equal(callback.status, 302, `sign-in callback: ${callback.status} ${await callback.text()}`);
  let admin = await send(new URL(callback.headers.get('location'), backend));
  for (let hops = 0; hops < 3 && admin.status === 302; hops++) admin = await send(new URL(admin.headers.get('location'), backend));
  const html = await admin.text();
  assert.equal(admin.status, 200, `/admin after sign-in: ${admin.status}`);
  assert.match(html, /orders\.import/);
  passed('staff sign in over TLS and see the jobs');
}

/** A request from a loopback address of its own, as another visitor. Settles with the response; its body is not read unless wanted. */
function send(from, path, { headers, body } = {}) {
  return new Promise((resolve, reject) => {
    const request = https.request(`${backend}${path}`, { localAddress: from, method: body ? 'POST' : 'GET', headers, agent: false }, resolve);
    request.on('error', reject);
    request.setTimeout(30_000, () => request.destroy(new Error(`No answer to ${path} from ${from}.`)));
    request.end(body);
  });
}

const statusOf = async (from, path, options) => {
  const response = await send(from, path, options);
  response.resume();
  return response.statusCode;
};

const within = (seconds, what, work) => Promise.race([work,
  new Promise((_, reject) => setTimeout(() => reject(new Error(`Not ${what} after ${seconds} seconds.`)), seconds * 1000).unref())]);

/** A browser with more tabs than it would open connections over HTTP/1.1: their streams and a call share one connection of HTTP/2. */
async function tabs() {
  const session = http2.connect(backend);
  const streams = [];
  try {
    assert.equal(await new Promise((resolve, reject) => session.once('connect', (_, socket) => resolve(socket.alpnProtocol)).once('error', reject)), 'h2');
    const headers = await headersOf('ada', 'customers', { 'content-type': 'application/json' });
    const post = (path, more, body) => {
      const request = session.request({ ':method': 'POST', ':path': path, ...headers, ...more });
      request.end(JSON.stringify(body));
      return request.setEncoding('utf8');
    };
    const tab = () => new Promise((resolve, reject) => {
      const stream = post('/v1/customers/events', { accept: 'text/event-stream' }, { jobs: [], scopes: [], after: null });
      streams.push(stream);
      let text = '';
      stream.on('error', reject).on('data', (data) => { if ((text += data).includes('event: ready')) resolve(); });
    });
    await within(30, 'twelve streams over one connection', Promise.all(Array.from({ length: 12 }, tab)));

    const call = post('/v1/customers/operations/case.list', { 'idempotency-key': key('ada') }, {});
    const status = new Promise((resolve, reject) => call.on('response', (answer) => resolve(answer[':status'])).on('error', reject));
    call.resume();
    assert.equal(await within(30, 'a call beside the streams', status), 200);
    assert.equal(streams.filter((stream) => !stream.closed).length, 12);
    passed('twelve tabs and a call over one connection of HTTP/2');
  } finally {
    for (const stream of streams) stream.close();
    session.close();
  }
}

/** The streams that one instance allows, through the proxy, and one address that holds requests it never finishes. */
async function crowd() {
  const streams = 5000, perAddress = 1000, unfinished = 3000;
  const headers = await headersOf('ada', 'customers', { 'content-type': 'application/json', accept: 'text/event-stream' });
  const body = JSON.stringify({ jobs: [], scopes: [], after: null });
  const address = (index) => `127.0.1.${1 + Math.floor(index / perAddress)}`;
  const open = [];
  const stream = async (index) => {
    const response = await send(address(index), '/v1/customers/events', { headers, body });
    assert.equal(response.statusCode, 200, `stream ${index + 1}`);
    response.socket.setTimeout(0);
    open.push(response);
    response.on('error', () => {}).resume();
  };
  for (let index = 0; index < streams; index += 100) await Promise.all(Array.from({ length: Math.min(100, streams - index) }, (_, more) => stream(index + more)));
  assert.equal(open.filter((response) => !response.complete && !response.destroyed).length, streams);
  passed(`${streams} live streams through the proxy`);

  // The first address has its thousand, and gets nothing more. The others are served.
  assert.equal(await statusOf(address(0), '/health/ready'), 429);
  assert.equal(await statusOf('127.0.2.1', '/health/ready'), 200);
  passed('the limit of one address');

  let closed = 0;
  const held = [];
  for (let index = 0; index < unfinished; index += 100) {
    await Promise.all(Array.from({ length: 100 }, () => new Promise((resolve) => {
      const socket = tls.connect({ host: '127.0.0.1', port: 443, localAddress: '127.0.0.66', servername: 'localhost' }, () => {
        socket.write('GET / HTTP/1.1\r\nHost: localhost\r\n', resolve);
      });
      socket.on('error', resolve).on('close', () => { closed++; resolve(); }).resume();
      held.push(socket);
    })));
  }
  assert.equal(await statusOf('127.0.2.2', '/health/ready'), 200, 'another address while one holds unfinished requests');
  passed('unfinished requests of one address leave the others served');
  await until('unfinished requests closed', () => closed === unfinished, 30);
  passed('unfinished requests are closed soon');
}

// ----------------------------------------------------------------

const command = process.argv[2] ?? 'all';
await until('ready', async () => (await fetch(`${backend}/health/ready`)).ok);
if (command === 'all') {
  await operationsAndLiveUpdates();
  await files();
  await oversized();
  await publicForm();
  await fileImport();
  await otherPortals();
  await staffPage();
  const health = await (await fetch(`${backend}/health/dependencies`)).json();
  assert.deepEqual(health, { dataverse: 'available', postgresql: 'available' });
} else if (command === 'tabs') {
  await tabs();
} else if (command === 'crowd') {
  await crowd();
} else if (command === 'applications') {
  // A contact reads with the application of pages, a job reads with the other one.
  await signedInCall();
  await publicForm();
  await oversized();
  const health = await (await fetch(`${backend}/health/dependencies`)).json();
  assert.deepEqual(health, { dataverse: 'available', postgresql: 'available' });
} else {
  await signedInCall();
}
passed(command);
process.exit(0);
