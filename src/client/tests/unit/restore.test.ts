import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Pace } from '../../src/pace.ts';
import { times } from '../../src/time.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, input, navigation, page, setup, show, until, wait } from './page.ts';

setup();

const scope = { name: 'case', key: ada };
const form = { scopes: [scope] };
const twoDays = 48 * 60 * 60 * 1000;

for (const seconds of [1, 120]) {
  test(`an automatic job read keeps Retry-After ${seconds}s across suspension without blocking other jobs`, async t => {
    const clock = Date.now;
    let elapsed = 0;
    t.mock.method(Date, 'now', () => clock() + elapsed);
    const calls: number[] = [];
    const deferred = t.mock.method(Pace.prototype, 'defer');
    const client = connect();
    fake.jobs.set(bram, { id: bram, state: 'running', version: 1 });
    fake.onRead = call => {
      if (!call.path.endsWith(ada)) return undefined as never;
      calls.push(Date.now());
      if (calls.length === 1) return problem(429, 'limited', {}, { 'Retry-After': String(seconds) });
      return { json: { id: ada, state: 'succeeded', version: 2 } };
    };
    const completed: string[] = [];
    client.follow({ jobs: [ada, bram] }, {
      onJob: job => { if (job.state === 'succeeded') completed.push(job.id); },
    });
    // The request can reach the server well before a slow reply reaches the client.
    await until(() => deferred.mock.calls.some(({ arguments: [line, delay] }) => line === 'job ' + ada && delay === seconds));
    assert.equal(calls.length, 1);
    navigation('pagehide');
    await until(() => fake.lastStream.closed);
    fake.jobs.set(bram, { id: bram, state: 'succeeded', version: 2 });
    navigation('pageshow');
    await until(() => completed.includes(bram));
    await wait(40);
    assert.equal(calls.length, 1, 'the first job still has to wait');
    if (seconds === 120) {
      // The next absence is long enough for the server's deadline to pass.
      navigation('pagehide');
      elapsed += twoDays;
      navigation('pageshow');
    }
    await until(() => completed.includes(ada));
    assert.ok(calls[1]! - calls[0]! >= seconds * 1000 - 5);
    assert.deepEqual(completed, [bram, ada]);
  });
}

test('a suspended hidden timer cannot hide two days away, and repeated wake signals produce a single read', async t => {
  const clock = Date.now;
  let elapsed = 0;
  t.mock.method(Date, 'now', () => clock() + elapsed);
  const values: number[] = [];
  let reads = 0, resets = 0;
  const client = connect();
  client.mount(form, {
    read: async () => ++reads,
    onData: n => values.push(n),
    onReset: () => resets++,
  });
  await until(() => values.length === 1);
  show('hidden');
  elapsed += twoDays;
  show('visible');
  input('focus');
  input('online');
  input('pointermove');
  await until(() => values.length === 2);
  await wait(40);
  assert.deepEqual(values, [1, 2]);
  assert.equal(resets, 1);
  assert.equal(fake.tokenRequests.length, 2);
  assert.equal(fake.streams.length, 2);
  assert.equal(fake.lastStream.call.json.after, '1');
});

test('a back-forward cache restore refreshes after authorization and preserves a pending action', async () => {
  const client = connect();
  let actions = 0, reads = 0, complete = () => {};
  const view = client.mount(form, { read: async () => ++reads });
  const save = () => view.once('save', async () => {
    actions++;
    await new Promise<void>(resolve => { complete = resolve; });
  });
  await until(() => reads === 1);
  const pending = save();
  await until(() => actions === 1);
  navigation('pagehide');
  await until(() => fake.lastStream.closed);
  assert.equal(view.signal.aborted, false);
  fake.onStream = stream => stream.send('reset', { reason: 'position' });
  navigation('pageshow');
  await until(() => fake.streams.length === 2);
  assert.equal(reads, 1);
  assert.equal(save(), pending);
  fake.lastStream.send('ready', { refused: [] }, '8');
  await until(() => reads === 2);
  complete();
  await pending;
  assert.equal(actions, 1);
  assert.equal(fake.tokenRequests.length, 2);
  navigation('pagehide', false);
  assert.ok(view.signal.aborted);
});

test('a stale in-flight read cannot hold up the restored form or publish a stale answer', async () => {
  times.hidden = 10;
  let reads = 0, release = () => {};
  const signals: AbortSignal[] = [], shown: number[] = [];
  const view = connect().mount(form, {
    async read(signal) {
      signals.push(signal);
      const n = ++reads;
      if (n === 1) await new Promise<void>(resolve => { release = resolve; });
      return n;
    },
    onData: n => shown.push(n),
  });
  await until(() => reads === 1);
  show('hidden');
  await until(() => fake.lastStream.closed);
  assert.equal(signals[0]?.aborted, true);
  view.refresh();
  show('visible');
  await until(() => shown.length > 0);
  release();
  await wait(25);
  assert.deepEqual(shown, [2]);
  assert.equal(reads, 2);
  assert.equal(view.signal.aborted, false);
  view.close();
  assert.ok(signals[1]?.aborted);
});

test('a visible page after laptop sleep rechecks once despite continuous pointer input', async t => {
  const clock = Date.now;
  let elapsed = 0;
  t.mock.method(Date, 'now', () => clock() + elapsed);
  let resets = 0, initial = 0;
  connect().follow(form, { onReset: () => resets++, onReady: () => initial++ });
  await until(() => initial === 1);
  elapsed += twoDays;
  for (let i = 0; i < 500; i++) input('pointermove');
  await until(() => resets === 1);
  await wait(25);
  assert.equal(initial, 1);
  assert.equal(fake.tokenRequests.length, 2);
  assert.equal(fake.streams.length, 2);
});

test('freeze and resume while still hidden wait for visibility and keep the original cursor', async () => {
  let resets = 0, changed = false;
  const client = connect();
  client.follow(form, { onReset: () => resets++, onChanged: () => { changed = true; } });
  await until(() => fake.streams.length);
  fake.lastStream.send('changed', { scope: scope.name, key: ada }, '8');
  await until(() => changed);
  show('hidden');
  page.dispatchEvent(new Event('freeze'));
  await until(() => fake.lastStream.closed);
  page.dispatchEvent(new Event('resume'));
  input('online');
  await wait(25);
  assert.equal(fake.streams.length, 1);
  show('visible');
  await until(() => resets === 1);
  assert.equal(fake.lastStream.call.json.after, '8');
});

test('a restore checks the session before a private reread or stream can start', async () => {
  let reads = 0;
  const ends: string[] = [];
  const client = connect();
  const view = client.mount(form, {
    read: async () => ++reads,
    onEnd: error => ends.push(error.code),
  });
  await until(() => reads === 1);
  navigation('pagehide');
  fake.user = null;
  navigation('pageshow');
  await until(() => ends.length);
  assert.deepEqual(ends, ['sign_in']);
  assert.equal(reads, 1);
  assert.equal(fake.streams.length, 1);
  assert.equal(view.signal.aborted, true);
});

test('a late stream frame after laptop sleep cannot publish a message from the old session', async t => {
  const clock = Date.now;
  let elapsed = 0;
  t.mock.method(Date, 'now', () => clock() + elapsed);
  let ready = false;
  const messages: string[] = [], ends: string[] = [];
  connect().mount(form, {
    onReady: () => { ready = true; },
    onMessage: message => messages.push(message.type),
    onEnd: error => ends.push(error.code),
  });
  await until(() => ready);
  fake.user = null;
  elapsed += twoDays;
  fake.lastStream.send('message', { type: 'old', data: {} }, '2');
  await wait(50);
  input();
  await until(() => ends.length);
  assert.deepEqual(ends, ['sign_in']);
  assert.deepEqual(messages, []);
});

test('one poll on restore with replayed changes requests one current snapshot', async () => {
  times.ready = 40;
  times.poll = 250;
  times.hidden = 10;
  fake.onStream = stream => stream.raw(': held\n\n');
  let reads = 0, polls = 0;
  fake.onPoll = () => {
    const changed = { event: 'changed', data: { scope: scope.name, key: ada } };
    return { json: { events: polls++ ? [changed, changed] : [], position: String(polls), reset: null, refused: [] } };
  };
  const modes: string[] = [];
  connect().mount(form, {
    read: async () => ++reads,
    onMode: mode => modes.push(mode),
  });
  await until(() => reads === 1);
  show('hidden');
  await until(() => modes.at(-1) === 'paused');
  show('visible');
  await until(() => modes.at(-1) === 'polling' && reads === 2);
  // The replayed changes belong to that same response and must not schedule an extra read.
  await wait(35);
  assert.equal(polls, 2);
  assert.equal(modes.at(-1), 'polling');
  assert.equal(reads, 2);
});

test('frequent stream traffic reuses one silence timer', async t => {
  times.silence = 80_005;
  const scheduled = t.mock.method(globalThis, 'setTimeout');
  let got = 0, ready = false;
  connect().follow(form, { onReady: () => { ready = true; }, onMessage: () => got++ });
  await until(() => ready);
  for (let i = 1; i <= 20; i++) {
    fake.lastStream.send('message', { type: 'update', data: {} });
    await until(() => got === i);
  }
  assert.equal(scheduled.mock.calls.filter(call => call.arguments[1] === times.silence).length, 1);
});

test('overlapping cache and freeze events do not repeat token renewal after pageshow', async () => {
  let resets = 0, ready = false;
  connect().follow(form, { onReset: () => resets++, onReady: () => { ready = true; } });
  await until(() => ready);
  navigation('pagehide');
  page.dispatchEvent(new Event('freeze'));
  navigation('pageshow');
  await until(() => resets === 1);
  page.dispatchEvent(new Event('resume'));
  input('focus');
  await wait(50);
  assert.equal(fake.tokenRequests.length, 2);
  assert.equal(fake.streams.length, 2);
  assert.equal(resets, 1);
});
