import assert from 'node:assert/strict';
import { test } from 'node:test';
import { times } from '../../src/time.ts';
import { ada } from '../../testing/index.ts';
import { connect, fake, navigation, reported, setup, until, wait } from './page.ts';

setup();

const id = '0190a000-0000-7000-8000-000000000001';
const scope = { name: 'case', key: ada };
const reads = () => fake.callsTo(`jobs/${id}`).length;

test('a dashboard with 24 components uses one stream and one job read per snapshot', async () => {
  const client = connect();
  fake.jobs.set(id, { id, state: 'running', version: 1 });
  const updates: number[][] = Array.from({ length: 24 }, () => []);
  const views = updates.map(versions => client.follow({ jobs: [id], scopes: [scope] }, {
    onJob(state) { versions.push(state.version); },
  }));
  await until(() => updates.every(versions => versions.length === 1));
  assert.equal(reads(), 1);
  assert.equal(fake.streams.length, 1);
  assert.deepEqual(fake.lastStream.call.json, { jobs: [id], scopes: [scope], after: null });

  fake.jobs.set(id, { id, state: 'running', version: 2 });
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => updates.every(versions => versions.length === 2));
  assert.equal(reads(), 2);

  fake.jobs.set(id, { id, state: 'succeeded', version: 3, result: { count: 72 } });
  fake.lastStream.send('job', { id, state: 'succeeded', version: 3 });
  await until(() => updates.every(versions => versions.length === 3));
  views.forEach(view => view.close());
  await until(() => fake.lastStream.closed);
  assert.equal(reads(), 3);
  assert.equal(fake.streams.length, 1);
  for (const versions of updates) assert.deepEqual(versions, [1, 2, 3]);
});

test('one component cannot corrupt job versions or the payload of another subscriber', async () => {
  const client = connect();
  fake.jobs.set(id, { id, state: 'running', version: 1, data: { number: 7 } });
  const versions: number[] = [];
  const values: unknown[] = [];
  const topics = { jobs: [id], scopes: [scope] };
  client.follow(topics, {
    onJob(state) {
      versions.push(state.version);
      state.version = 100;
      if (state.data) (state.data as { number: number }).number = 0;
    },
    onMessage(message) { (message.data as { number: number }).number = 0; },
  });
  client.follow(topics, {
    onJob(state) { values.push(state.data ?? state.version); },
    onMessage(message) { values.push(message.data); },
  });
  await until(() => values.length === 1 && versions.length === 1);
  fake.lastStream.send('message', { scope: 'case', key: ada, type: 'edit', data: { number: 8 } });
  fake.lastStream.send('job', { id, state: 'running', version: 2 });
  fake.lastStream.send('message', { type: 'notice', data: { number: 9 } });
  await until(() => values.length === 4);
  assert.deepEqual(values, [{ number: 7 }, { number: 8 }, 2, { number: 9 }]);
  assert.deepEqual(versions, [1, 2]);
});

test('closing a component during a shared read keeps the others alive and releases the last job', async () => {
  const client = connect();
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  fake.onRead = async () => {
    await gate;
    return { json: { id, state: 'running', version: 1 } };
  };
  const seen: string[] = [];
  const first = client.follow({ jobs: [id] }, { onJob: () => seen.push('closed') });
  const second = client.follow({ jobs: [id] }, { onJob: () => seen.push('open') });
  client.follow({ scopes: [scope] }, {});
  try {
    await until(() => reads() > 0);
    first.close();
  } finally { release(); }
  await until(() => seen.length > 0);
  assert.deepEqual(seen, ['open']);
  assert.equal(reads(), 1);
  assert.equal(fake.streams.length, 1);
  second.close();
  await until(() => fake.streams.length === 2);
  assert.deepEqual(fake.lastStream.call.json.jobs, []);
  assert.deepEqual(fake.lastStream.call.json.scopes, [scope]);
  await wait(20);
  assert.equal(fake.streams.length, 2);
});

test('a broken callback property cannot disconnect other components', async () => {
  const client = connect();
  const mistake = new Error('render');
  client.follow({ messages: true }, { get onMessage(): never { throw mistake; } });
  let received = 0;
  client.follow({ messages: true }, { onMessage() { received++; } });
  await until(() => fake.streams.length === 1);
  fake.lastStream.send('message', { type: 'notice' });
  await until(() => received || fake.streams.length > 1);
  assert.equal(received, 1);
  assert.deepEqual(reported, [mistake]);
  assert.equal(fake.streams.length, 1);
});

test('a final version pending at suspension still sets the minimum for the restored read', async () => {
  const client = connect();
  const versions: number[] = [];
  times.poll = 50;
  fake.jobs.set(id, { id, state: 'running', version: 1 });
  client.follow({ jobs: [id] }, { onJob(state) { versions.push(state.version); } });
  await until(() => versions.length === 1);
  fake.lastStream.send('job', { id, state: 'succeeded', version: 3 });
  await until(() => reads() === 2);
  navigation('pagehide');
  fake.jobs.set(id, { id, state: 'running', version: 2 });
  navigation('pageshow');
  await until(() => reads() >= 3);
  fake.jobs.set(id, { id, state: 'succeeded', version: 3 });
  await until(() => versions.at(-1) === 3);
  assert.deepEqual(versions, [1, 3]);
});

test('a late component never sees a read overtaken by a newer event before it joined', async () => {
  const client = connect();
  const first: number[] = [], second: number[] = [];
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  let calls = 0;
  fake.onRead = async () => {
    const version = ++calls;
    if (version === 2) await gate;
    return { json: { id, version, state: 'running' } };
  };
  client.follow({ jobs: [id] }, { onJob(state) { first.push(state.version); } });
  await until(() => first.length === 1);
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => calls === 2);
  fake.lastStream.send('job', { id, state: 'running', version: 3 });
  await until(() => first.includes(3));
  client.follow({ jobs: [id] }, { onReady: release, onJob(state) { second.push(state.version); } });
  await until(() => second.includes(3));
  assert.deepEqual(first, [1, 3]);
  assert.deepEqual(second, [3]);
});

test('a component joining during the final read shares its result without a second request', async () => {
  const client = connect();
  const seen: number[] = [];
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  fake.onRead = async () => {
    await gate;
    return { json: { id, state: 'succeeded', version: 3 } };
  };
  client.follow({ jobs: [id] }, { onJob(state) { seen.push(state.version); } });
  await until(() => reads() === 1);
  client.follow({ jobs: [id] }, { onReady: release, onJob(state) { seen.push(state.version); } });
  await until(() => seen.length === 2);
  await wait(30);
  assert.deepEqual(seen, [3, 3]);
  assert.equal(reads(), 1);
});

test('all-tab type filters keep independent widgets on one stream through pause and teardown', async () => {
  const client = connect();
  const messages: string[] = [];
  const claims: string[][] = [];
  fake.onNotifications = call => {
    const filters = call.json.subscriptions ?? [];
    claims.push(filters.map((entry: { type: string }) => entry.type));
    return { json: { notifications: [], leaseSeconds: 30 } };
  };
  const chat = client.mount({ scopes: [scope], notifications: ['comment'] }, {
    onMessage(message) { messages.push('chat ' + message.type); },
  });
  const news = client.follow({ notifications: ['maintenance'] }, {
    onMessage(message) { messages.push('site ' + message.type); },
  });
  const all = client.follow({ messages: true }, { onMessage(message) { messages.push('all ' + message.type); } });
  await until(() => claims.length > 0);
  assert.equal(fake.streams.length, 1);
  fake.lastStream.send('message', { type: 'maintenance' });
  fake.lastStream.send('message', { type: 'comment', scope: scope.name, key: scope.key });
  fake.lastStream.send('message', { type: 'other' });
  await until(() => messages.length >= 4);
  assert.deepEqual(messages, ['site maintenance', 'all maintenance', 'chat comment', 'all other']);
  navigation('pagehide');
  news.close();
  navigation('pageshow');
  await until(() => claims.length >= 2);
  assert.deepEqual([...new Set(claims.at(-1))], ['comment']);
  chat.close();
  await until(() => fake.lastStream.call.json.scopes.length === 0);
  fake.lastStream.send('message', { type: 'maintenance' });
  await until(() => messages.at(-1) === 'all maintenance');
  all.close();
  await until(() => fake.lastStream.closed);
});

test('inbox wake-ups are requested only while a participating component is present', async () => {
  const client = connect();
  let ready = false;
  const ordinary = client.follow({ messages: true }, { onReady() { ready = true; } });
  await until(() => ready);
  assert.equal('notices' in fake.lastStream.call.json, false);
  fake.onNotifications = () => ({ json: { notifications: [], leaseSeconds: 30 } });
  const a = client.follow({ notifications: ['reminder'] }, { onMessage() {} });
  await until(() => fake.callsTo('notifications').length > 0);
  assert.equal(fake.lastStream.call.json.notices, true);
  const b = client.follow({ notifications: ['other'] }, { onMessage() {} });
  a.close();
  await until(() => fake.callsTo('notifications').length > 1);
  assert.equal(fake.streams.length, 2);
  b.close();
  await until(() => fake.streams.length === 3);
  assert.equal('notices' in fake.lastStream.call.json, false);
  assert.equal(fake.lastStream.call.json.after, '1');
  ordinary.close();
});
