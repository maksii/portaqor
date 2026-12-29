import assert from 'node:assert/strict';
import { test } from 'node:test';
import { fakePortaqor, once, problem, type FakePortaqor, type RouteLike } from '../../testing/index.ts';
import type { Change, JobState, Message } from '../../src/index.ts';
import { ada, bram } from '../../testing/index.ts';
import { connect, fake, setup, until } from './page.ts';

setup();

const topics = { scopes: [{ name: 'order', key: ada }], notifications: ['order.moved'] };

/** What a browser test tool gives to a handler of a route. */
function caught(url: string, { method = 'POST', headers = {}, body = '' } = {}) {
  const answers: { status: number; headers: Record<string, string>; body: any }[] = [];
  const other: string[] = [];
  const route: RouteLike = {
    request: () => ({ method: () => method, url: () => url, headers: () => headers, postDataBuffer: () => new TextEncoder().encode(body) }),
    fulfill: async answer => { answers.push(answer); },
    abort: async reason => { other.push(`abort ${reason}`); },
    fallback: async () => { other.push('fallback'); },
  };
  return { route, answers, other };
}

test('published events arrive at the pages that follow them, also after a lost connection', async () => {
  const changes: Change[] = [];
  const messages: Message[] = [];
  let ready = 0;
  const client = connect({ site: 'another-site' });
  client.follow(topics, {
    onReady: () => { ready++; }, onChanged: change => { changes.push(change); }, onMessage: message => { messages.push(message); },
  });
  await until(() => ready);
  fake.publish('changed', { scope: 'order', key: bram });
  fake.publish('changed', { scope: 'order', key: ada });
  await until(() => changes.length);
  fake.lastStream.drop();
  fake.publish('message', { type: 'order.moved', data: { region: 1 } });
  await until(() => messages.length);
  assert.deepEqual(changes, [{ scope: 'order', key: ada }]);
  assert.equal(messages.length, 1);
  assert.equal(fake.streams.length, 2);
  assert.equal(fake.callsTo('events').length, 2);
});

test('a job follows the changes of a test to its end', async () => {
  const client = connect();
  const job = await client.startJob('order.export', { orderId: ada });
  const states: JobState[] = [];
  const end = job.finished(state => { states.push(state); });
  await until(() => fake.streams.length);
  fake.updateJob(job.id, { state: 'running', percent: 50 });
  await until(() => states.some(state => state.percent === 50));
  fake.updateJob(job.id, { state: 'succeeded', result: { rows: 3 } });
  assert.deepEqual((await end).result, { rows: 3 });
  assert.throws(() => fake.updateJob(bram, {}), /was not started/);
  fake.onAction = call => call.path.endsWith('/cancel') ? problem(409, 'conflict') : { status: 202, json: {} };
  await assert.rejects(job.cancel(), { code: 'conflict' });
});

test('a topic can be refused', async () => {
  const refused: string[] = [];
  fake.mayFollow = ({ scope }) => scope !== 'region';
  connect().follow({ scopes: [...topics.scopes, { name: 'region', key: '1' }] }, { onRefused: list => { refused.push(...list.map(topic => JSON.stringify(topic))); } });
  await until(() => refused.length);
  assert.deepEqual(refused, ['{"name":"region","key":"1"}']);
});

test('a repeated request gets the first answer, and other keys do their own work', async () => {
  let runs = 0;
  fake.operations['order.note'] = once(() => ({ json: ++runs }));
  const client = connect();
  assert.equal(await client.run('order.note', {}, { key: 'a'.repeat(43) }), 1);
  assert.equal(await client.run('order.note', {}, { key: 'a'.repeat(43) }), 1);
  assert.equal(await client.run('order.note', {}, { key: 'b'.repeat(43) }), 2);
});

test('a file is answered byte by byte', async () => {
  const bytes = Uint8Array.from([0, 255, 10, 128]);
  fake.operations['order.print'] = () => ({ bytes, headers: { 'Content-Disposition': 'attachment; filename="a.bin"' } });
  const file = await connect().download('order.print');
  assert.deepEqual(new Uint8Array(await file.arrayBuffer()), bytes);
});

test('caught requests get the same answers without a network', async () => {
  fake.operations['order.read'] = call => ({ json: { title: call.json.id } });
  const api = 'https://api.example.com/v1/customers';
  const token = caught('https://portal.example.com/_services/auth/token', {
    headers: { 'x-requested-with': 'XMLHttpRequest' }, body: 'client_id=portaqor&nonce=n&state=s',
  });
  await fake.route(token.route);
  const jwt: string = token.answers[0]!.body;
  assert.equal(token.answers[0]!.headers['state'], 's');
  assert.equal(JSON.parse(Buffer.from(jwt.split('.')[1]!, 'base64url').toString()).iss, 'portal.example.com');

  const headers = { origin: 'https://portal.example.com', authorization: `Bearer ${jwt}` };
  const read = caught(`${api}/operations/order.read`, { headers, body: '{"id":"A"}' });
  await fake.route(read.route);
  assert.equal(read.answers[0]!.body, '{"title":"A"}');
  assert.equal(read.answers[0]!.headers['Access-Control-Allow-Origin'], headers.origin);
  assert.equal(fake.callsTo('operations/order.read').length, 1);

  const ask = (after: string | null, accept = 'text/event-stream') =>
    caught(`${api}/events`, { headers: { ...headers, accept }, body: JSON.stringify({ jobs: [], scopes: topics.scopes, after }) });
  const first = ask(null);
  await fake.route(first.route);
  assert.equal(first.answers[0]!.body, 'id: 1\nevent: ready\ndata: {"refused":[]}\n\nevent: end\ndata: {"reason":"time"}\n\n');
  fake.publish('changed', { scope: 'order', key: ada });
  const second = ask('1');
  await fake.route(second.route);
  assert.equal(second.answers[0]!.status, 429);
  const poll = ask('1', 'application/json; presence=1');
  await fake.route(poll.route);
  assert.deepEqual(JSON.parse(poll.answers[0]!.body), {
    events: [{ event: 'changed', data: { scope: 'order', key: ada }, id: '2' }], position: '2', reset: null, refused: [],
  });

  const elsewhere = caught('https://portal.example.com/orders', { method: 'GET' });
  await fake.route(elsewhere.route);
  fake.operations['lost'] = () => ({ drop: true });
  const lost = caught(`${api}/operations/lost`, { headers });
  await fake.route(lost.route);
  assert.deepEqual([...elsewhere.other, ...lost.other], ['fallback', 'abort connectionreset']);
});

test('two fakes share nothing', async () => {
  const other: FakePortaqor = await fakePortaqor();
  try {
    other.operations['order.read'] = () => ({ json: 1 });
    assert.equal(await connect({ url: other.apiUrl, tokenProvider: other.tokenProvider }).run('order.read'), 1);
    assert.equal(fake.calls.length, 0);
  } finally {
    await other.stop();
  }
});

test('job starts in the fake can be repeated and looked up with the original key', async () => {
  const client = connect();
  const key = crypto.randomUUID();
  const job = await client.startJob('report', {}, { key });
  assert.equal((await client.startJob('report', {}, { key })).id, job.id);
  const lookup = await fetch(fake.apiUrl + '/v1/customers/job-starts/report', {
    method: 'POST', headers: { 'Idempotency-Key': key, Authorization: fake.calls[0]!.headers['authorization']! }, body: '{}',
  });
  assert.deepEqual(await lookup.json(), { id: job.id });
  assert.equal(fake.jobs.size, 1);
});

test('the fake sends a closed cancellation point and omits oversized progress only from the event', async () => {
  const client = connect();
  const job = await client.startJob('report');
  const states: JobState[] = [];
  client.follow({ jobs: [job] }, { onJob: state => states.push(state) });
  await until(() => states.length);
  const data = { value: 'é'.repeat(520) };
  fake.updateJob(job.id, { state: 'running', can: { cancel: false }, data });
  await until(() => states.length === 2);
  assert.deepEqual(states[1]!.can, { cancel: false });
  assert.equal(states[1]!.dataOmitted, true);
  assert.equal(states[1]!.data, undefined);
  assert.deepEqual((await job.state()).data, data);
});

test('the fake parses JSON values other than objects', async () => {
  fake.operations['numbers'] = call => ({ json: call.json });
  const client = connect();
  for (const input of [[1, 2, 3], 12, false, 'text']) assert.deepEqual(await client.run('numbers', input), input);
});

test('a different contact or site reusing the same key gets no earlier answers', async () => {
  let runs = 0;
  fake.operations['write'] = once(() => ({ json: ++runs }));
  const key = crypto.randomUUID();
  const first = connect();
  const answer = await first.run('write', {}, { key });
  const job = await first.startJob('report', {}, { key });
  first.close();
  fake.user = bram;
  const other = connect();
  assert.notEqual(await other.run('write', {}, { key }), answer);
  assert.notEqual((await other.startJob('report', {}, { key })).id, job.id);
  const partner = connect({ site: 'partners' });
  assert.equal(await partner.run('write', {}, { key }), 3);
});

test('jobs in the fake are cancellable until the job closes cancellation or ends', async () => {
  const client = connect();
  const job = await client.startJob('report');
  assert.equal((await job.state()).can?.cancel, true);
  fake.updateJob(job.id, { state: 'running', can: { cancel: false } });
  await assert.rejects(job.cancel(), { code: 'conflict', reason: 'too_late' });
  const done = await client.startJob('report');
  fake.updateJob(done.id, { state: 'succeeded' });
  assert.equal((await done.state()).can?.cancel, false);
});

test('client.jobs on the fake lists only the signed-in contact’s jobs for that site', async () => {
  const first = connect();
  const older = await first.startJob('report');
  const current = await first.startJob('report');
  await connect({ site: 'partners' }).startJob('report');
  await connect({ clientId: undefined }).startJob('report');
  assert.deepEqual((await first.jobs()).map(({ id }) => id), [current.id, older.id]);
  first.close();
  fake.user = bram;
  assert.deepEqual(await connect().jobs(), []);
});

test('even names found on Object.prototype require a registered operation', async () => {
  await assert.rejects(connect().run('constructor'), { code: 'denied' });
});

test('the fake rejects a changed input under a previously used key', async () => {
  const client = connect();
  const key = crypto.randomUUID();
  fake.operations['write'] = once(call => ({ json: call.json }));
  await client.run('write', { value: 1 }, { key });
  await assert.rejects(client.run('write', { value: 2 }, { key }), { code: 'key_reused' });
  await client.startJob('report', { value: 1 }, { key });
  await assert.rejects(client.startJob('report', { value: 2 }, { key }), { code: 'key_reused' });
  assert.equal(fake.jobs.size, 1);
});

test('the fake compares file bytes independently of each multipart boundary', async () => {
  const client = connect();
  const key = crypto.randomUUID();
  const upload = (byte: number) => client.startJob('import', {}, { key, file: new Blob([Uint8Array.of(byte)]) });
  const first = await upload(255);
  assert.equal((await upload(255)).id, first.id);
  await assert.rejects(upload(254), { code: 'key_reused' });
});
