import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { PortaqorError, QueuedWrite, TabStorage } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { bram, problem, type Answer } from '../../testing/index.ts';
import { connect, fake, setup, show, signIn, until, wait } from './page.ts';

setup();

/** Tab storage as a browser has it. */
function tab() {
  const data = new Map<string, string>();
  const storage: TabStorage = {
    getItem: key => data.get(key) ?? null,
    setItem: (key, value) => { data.set(key, value); },
    removeItem: key => { data.delete(key); },
  };
  return { data, jobStorage: () => storage };
}

/** Does the work of each key once, like the server. */
function once(work: (input: any) => Answer = () => ({ json: 1 })) {
  const done = new Map<string, Answer>();
  const inputs: unknown[] = [];
  return {
    inputs,
    handler: ({ headers, json }: { headers: Record<string, string | undefined>; json: unknown }) => {
      const key = headers['idempotency-key']!;
      if (!done.has(key)) {
        inputs.push(json);
        done.set(key, work(json));
      }
      return done.get(key)!;
    },
  };
}

function results() {
  const list: [QueuedWrite, string | undefined, string | undefined][] = [];
  return { list, onQueueResult: (write: QueuedWrite, error?: PortaqorError) => { list.push([write, error?.code, error?.outcome]); } };
}

test('a queued write is sent at once, in order, and leaves nothing behind', async () => {
  const { data, jobStorage } = tab();
  const { inputs, handler } = once();
  const { list, onQueueResult } = results();
  fake.operations['order.note'] = handler;
  const client = connect({ jobStorage, onQueueResult });
  const input = { text: 'a' };
  const first = client.queue('order.note', input);
  // What the page changes later is not part of the write.
  input.text = 'changed';
  await Promise.all([first, client.queue('order.note', { text: 'b' }), client.queue('order.note', { text: 'c' })]);
  await until(() => list.length === 3);
  assert.deepEqual(inputs, [{ text: 'a' }, { text: 'b' }, { text: 'c' }]);
  assert.deepEqual(list[0], [{ name: 'order.note', input: { text: 'a' } }, undefined, undefined]);
  assert.equal(data.size, 0);
  // Equal writes are two writes.
  await client.queue('order.note', { text: 'c' });
  await until(() => list.length === 4);
  assert.equal(inputs.length, 4);
});

test('leaving at once keeps the write without waiting, and the next page finishes it with the same key', async () => {
  const { data, jobStorage } = tab();
  const { inputs, handler } = once();
  let answers = false;
  // The first page is gone before the answer arrives, although the server has done the work.
  fake.operations['order.note'] = call => { const answer = handler(call); return answers ? answer : { hang: true }; };
  const first = connect({ jobStorage });
  await signIn(first);
  await wait(5);
  void first.queue('order.note', { text: 'a' });
  const stored = JSON.stringify([...data]);
  assert.ok(stored.includes('order.note'));
  await until(() => inputs.length);
  assert.ok(!stored.includes(fake.callsTo('operations/order.note')[0]!.headers['authorization']!.slice(7)));
  first.close();
  answers = true;

  const { list, onQueueResult } = results();
  connect({ jobStorage, onQueueResult });
  await until(() => list.length);
  const calls = fake.callsTo('operations/order.note');
  assert.equal(calls.length, 2);
  assert.equal(new Set(calls.map(call => call.headers['idempotency-key'])).size, 1);
  assert.deepEqual(inputs, [{ text: 'a' }]);
  assert.equal(data.size, 0);
});

test('a write of another user is dropped unread, also one that waits when the user signs out', async () => {
  const { data, jobStorage } = tab();
  fake.operations['order.note'] = () => ({ hang: true });
  const first = connect({ jobStorage });
  await first.queue('order.note', { text: 'a' });
  await until(() => fake.callsTo('operations/order.note').length);
  first.close();
  fake.user = bram;
  const { list, onQueueResult } = results();
  const next = connect({ jobStorage, onQueueResult });
  await until(() => data.size === 0);
  await wait(30);
  assert.equal(fake.callsTo('operations/order.note').length, 1);
  assert.deepEqual(list, []);

  await next.queue('order.note', { text: 'b' });
  assert.equal(data.size, 1);
  next.endSession();
  assert.equal(data.size, 0);
});

test('a refusal drops the write and tells the page, and the next one goes on', async () => {
  const { data, jobStorage } = tab();
  const { list, onQueueResult } = results();
  fake.operations['order.note'] = call => call.json.text === 'a' ? problem(403, 'denied') : { json: 1 };
  const client = connect({ jobStorage, onQueueResult });
  await client.queue('order.note', { text: 'a' });
  await client.queue('order.note', { text: 'b' });
  await until(() => list.length === 2);
  assert.deepEqual(list.map(([, ...rest]) => rest), [['denied', 'not_done'], [undefined, undefined]]);
  assert.equal(fake.calls.length, 2);
  assert.equal(data.size, 0);
});

test('a refusal after a lost answer does not claim that nothing was done, also on the next page', async () => {
  const { jobStorage } = tab();
  fake.operations['order.note'] = () => ({ hang: true });
  const first = connect({ jobStorage });
  await first.queue('order.note');
  await until(() => fake.calls.length);
  first.close();
  fake.operations['order.note'] = () => problem(403, 'denied');
  const { list, onQueueResult } = results();
  connect({ jobStorage, onQueueResult });
  await until(() => list.length);
  assert.deepEqual(list[0]!.slice(1), ['denied', 'unknown']);
});

test('without a connection a write is kept and repeated until it expires', async t => {
  Object.assign(times, { retry: 1, reconnect: 10, reconnectMost: 20 });
  const { data, jobStorage } = tab();
  const { list, onQueueResult } = results();
  let online = false;
  fake.operations['order.note'] = () => online ? { json: 1 } : { drop: true };
  const client = connect({ jobStorage, onQueueResult });
  await client.queue('order.note', { text: 'a' });
  await until(() => fake.callsTo('operations/order.note').length > 8);
  assert.equal(new Set(fake.callsTo('operations/order.note').map(call => call.headers['idempotency-key'])).size, 1);
  assert.equal(data.size, 1);
  online = true;
  await until(() => list.length === 1);
  assert.equal(list[0]![1], undefined);

  online = false;
  await client.queue('order.note', { text: 'b' }, { expiresIn: 60 });
  await until(() => fake.callsTo('operations/order.note').some(call => call.json.text === 'b'));
  assert.equal(data.size, 1);
  const clock = Date.now;
  t.mock.method(Date, 'now', () => clock() + 61_000);
  await until(() => list.length === 2);
  assert.deepEqual(list[1]!.slice(1), ['expired', 'unknown']);
  assert.equal(data.size, 0);
});

test('a page that opens in the background sends nothing until somebody looks at it', async () => {
  const { jobStorage } = tab();
  fake.operations['order.note'] = () => ({ hang: true });
  const first = connect({ jobStorage });
  await first.queue('order.note');
  first.close();
  show('hidden');
  const { list, onQueueResult } = results();
  const next = connect({ jobStorage, onQueueResult });
  fake.operations['order.note'] = () => ({ json: 1 });
  const requests = fake.tokenRequests.length;
  await wait(30);
  assert.equal(fake.tokenRequests.length, requests);
  show('visible');
  await until(() => list.length === 1);
  next.close();
});

test('a queue needs a user, storage, a registered name, JSON and a time that the server keeps the key', async () => {
  const { jobStorage } = tab();
  await assert.rejects(connect().queue('order.note'), { code: 'invalid' });
  await assert.rejects(connect({ clientId: undefined, jobStorage }).queue('order.note'), { code: 'invalid' });
  const client = connect({ jobStorage });
  await assert.rejects(client.queue('../order'), { code: 'invalid' });
  await assert.rejects(client.queue('order.note', 1n), { code: 'invalid' });
  for (const expiresIn of [0, -1, NaN, 86_401]) await assert.rejects(client.queue('order.note', {}, { expiresIn }), { code: 'invalid' });
  assert.equal(fake.calls.length, 0);
  fake.user = null;
  await assert.rejects(client.queue('order.note'), { code: 'sign_in' });
  client.close();
  await assert.rejects(client.queue('order.note'), { code: 'closed' });
  const full = connect({ jobStorage: () => ({ ...jobStorage(), setItem() { throw new Error('full'); } }) });
  fake.user = bram;
  await assert.rejects(full.queue('order.note'), { code: 'unavailable' });
});

test('returning to an empty queue does not request a token', async () => {
  const { jobStorage } = tab();
  connect({ jobStorage });
  show('hidden');
  show('visible');
  await wait(50);
  assert.equal(fake.tokenRequests.length, 0);
});

test('a write expiring during a transport retry is never sent late', async t => {
  const { jobStorage } = tab();
  const { list, onQueueResult } = results();
  const clock = Date.now;
  let later = false;
  t.mock.method(Date, 'now', () => clock() + (later ? 61_000 : 0));
  fake.operations['order.note'] = () => {
    later = true;
    return { drop: true };
  };
  await connect({ jobStorage, onQueueResult }).queue('order.note', {}, { expiresIn: 60 });
  await until(() => list.length);
  assert.deepEqual(list[0]!.slice(1), ['expired', 'unknown']);
  assert.equal(fake.calls.length, 1);
});

test('an unrelated draft cannot replace a queued write', async () => {
  const { jobStorage } = tab();
  const client = connect({ jobStorage });
  const draft = client.tabStore('portaqor.queue');
  await draft.set('draft');
  const { list, onQueueResult } = results();
  fake.operations['note'] = () => ({ json: true });
  const next = connect({ jobStorage, onQueueResult });
  await next.queue('note', {});
  await until(() => list.length);
  assert.deepEqual(list, [[{ name: 'note', input: {} }, undefined, undefined]]);
  assert.equal(await draft.get(), 'draft');
});

test('after the first operation resolves a write is saved synchronously even with slow owner hashing', async t => {
  const { data, jobStorage } = tab();
  const client = connect({ jobStorage });
  const digest = crypto.subtle.digest.bind(crypto.subtle);
  t.mock.method(crypto.subtle, 'digest', async (...args: Parameters<typeof digest>) => {
    await wait(100);
    return digest(...args);
  });
  fake.operations['read'] = () => ({ json: true });
  fake.operations['note'] = () => ({ hang: true });
  await client.run('read');
  const write = client.queue('note');
  const kept = JSON.stringify([...data]).includes('note');
  await write;
  assert.ok(kept);
});

test('server delay does not make an expired write wait or allow a later write to send it early', async () => {
  const { jobStorage } = tab();
  const { list, onQueueResult } = results();
  const client = connect({ jobStorage, onQueueResult });
  fake.operations['old'] = () => problem(429, 'limited', {}, { 'Retry-After': '60' });
  fake.operations['next'] = () => ({ json: true });
  await client.queue('old', {}, { expiresIn: 0.3 });
  await until(() => fake.callsTo('operations/old').length);
  await wait(25);
  await client.queue('next');
  await until(() => list.length === 2);
  assert.deepEqual(list.map(([, code]) => code), ['expired', undefined]);
  assert.equal(fake.callsTo('operations/old').length, 1);
});

test('a damaged stored write cannot be resent with a fresh key or block the next write', async () => {
  const { jobStorage, data } = tab();
  const first = connect({ jobStorage });
  await signIn(first);
  const a = first.queue('note', { value: 'old' });
  const b = first.queue('note', { value: 'next' });
  first.close();
  await Promise.all([a, b]);
  const [key, text] = [...data][0]!;
  const saved = JSON.parse(text);
  delete saved.values[0][1][0].key;
  data.set(key, JSON.stringify(saved));
  fake.operations['note'] = () => ({ json: true });
  connect({ jobStorage });
  await until(() => data.size === 0);
  assert.deepEqual(fake.calls.map(call => call.json), [{ value: 'next' }]);
});
