import assert from 'node:assert/strict';
import { test } from 'node:test';
import { PortaqorError } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, problem } from '../../testing/index.ts';
import { connect, fake, reported, setup, until, wait } from './page.ts';

setup();

const scope = { name: 'case-form', key: ada };
const form = { scopes: [scope] };

test('closing the last form for a scope releases presence while keeping other topics and the cursor', async () => {
  const client = connect();
  let ready = 0;
  client.follow({ messages: true }, { onReady: () => ready++ });
  const a = client.follow(form, { onReady: () => ready++ });
  const b = client.follow(form, { onReady: () => ready++ });
  await until(() => ready === 3);
  a.close();
  await wait(25);
  assert.equal(fake.streams.length, 1);
  b.close();
  await until(() => fake.streams.length === 2);
  assert.deepEqual(fake.lastStream.call.json, { scopes: [], jobs: [], after: '1' });
  assert.equal(ready, 3);
});

test('one read at a time, obsolete results discarded, reset and changes coalesced, and refresh after an error', async () => {
  const reads: number[] = [], shown: number[] = [], errors: unknown[] = [];
  let release = () => {};
  const held = new Promise<void>(resolve => { release = resolve; });
  let changed = 0, reset = 0;
  const view = connect().mount(form, {
    async read() {
      const n = reads.push(1);
      if (n === 1) await held;
      if (n === 3) throw new Error('offline');
      return n;
    },
    onData: n => shown.push(n),
    onChanged: () => changed++,
    onReset: () => reset++,
    onError: error => errors.push(error),
  });
  await until(() => reads.length === 1);
  fake.lastStream.send('changed', { scope: scope.name, key: ada });
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => changed && reset);
  assert.equal(reads.length, 1);
  release();
  await until(() => shown.length > 0);
  assert.deepEqual(shown, [2]);
  view.refresh();
  await until(() => errors.length);
  view.refresh();
  await until(() => shown.length === 2);
  assert.deepEqual(shown, [2, 4]);
  view.close();
  view.refresh();
  assert.ok(view.signal.aborted);
  assert.deepEqual(reported, []);
});

test('mount handles messages alone, shares one pending action, and cancels work on unmount', async () => {
  const page = new AbortController();
  const messages: string[] = [];
  const view = connect().mount({ messages: true }, {
    signal: page.signal, onMessage: message => messages.push(message.type),
  });
  await until(() => fake.streams.length);
  fake.lastStream.send('message', { type: 'maintenance', data: {} });
  await until(() => messages.length);
  let calls = 0;
  const save = async () => ++calls;
  const first = view.once('save', save);
  assert.equal(first, view.once('save', save));
  assert.equal(await first, 1);
  assert.equal(await view.once('save', save), 2);
  await assert.rejects(view.once('save', async () => { throw new Error('failed'); }), /failed/);
  assert.equal(await view.once('save', save), 3);
  const pending = view.once('pending', () => new Promise<never>(() => {}));
  page.abort(new Error('gone'));
  await assert.rejects(pending, /gone/);
  await assert.rejects(view.once('save', save), /gone/);
  assert.equal(calls, 3);
  await until(() => fake.lastStream.closed);
});

test('refusal cancels the entire dependent view and ignores late reads', async () => {
  const client = connect();
  let finish = () => {};
  let refused = 0, shown = 0;
  const view = client.mount({ ...form, messages: true }, {
    read: () => new Promise<void>(resolve => { finish = resolve; }),
    onData: () => shown++,
    onRefused: () => refused++,
  });
  await until(() => fake.streams.length);
  fake.lastStream.send('ready', { refused: [0] }, '2');
  await until(() => refused === 1);
  assert.ok(view.signal.aborted);
  finish();
  await wait(10);
  assert.equal(shown, 0);
});

test('a session end aborts a view including its pending work, and reports the terminal reason once', async () => {
  const client = connect();
  const ends: string[] = [];
  const view = client.mount(form, { onEnd: error => ends.push(error.code) });
  await until(() => fake.streams.length);
  client.close();
  assert.equal(view.signal.aborted, true);
  assert.deepEqual(ends, ['closed']);
});

test('message keys suppress replay per view, retain distinct events, and evict old keys', async () => {
  const client = connect();
  const counts = [0, 0];
  const open = (slot: number) => client.mount<{ title: string }>({ messages: true }, {
    messageKey: ({ data }) => (data as { id?: string }).id,
    onMessage: () => { counts[slot] = (counts[slot] ?? 0) + 1; },
  });
  const first = open(0);
  await until(() => fake.streams.length);
  const send = (id?: string) => fake.lastStream.send('message', { type: 'notice', data: { id, title: 'Same' } });
  send('a');
  send('a');
  send('b');
  send();
  send();
  await until(() => counts[0] === 4);
  fake.lastStream.drop();
  await until(() => fake.streams.length === 2);
  const next = open(1);
  await wait(25);
  send('a');
  send('c');
  await until(() => counts[1] === 2);
  assert.deepEqual(counts, [5, 2]);
  for (let i = 0; i < 256; i++) send(String(i));
  send('a');
  await until(() => counts[1] === 259);
  assert.deepEqual(counts, [262, 259]);
  first.close();
  next.close();
});

test('parent cancellation before mount never opens a subscription', async () => {
  const client = connect();
  assert.throws(() => client.mount(form, { signal: AbortSignal.abort(new Error('gone')) }), /gone/);
  await wait(15);
  assert.equal(fake.streams.length, 0);
});

test('continuous changes do not starve a slow reader, and a final read catches up', async () => {
  const reads: (() => void)[] = [], shown: number[] = [];
  const view = connect().mount(form, {
    read: () => new Promise<number>(resolve => { reads.push(() => resolve(reads.length)); }),
    onData: n => shown.push(n),
  });
  for (let i = 0; i < 3; i++) {
    await until(() => reads.length === i + 1);
    view.refresh();
    reads[i]!();
  }
  await until(() => reads.length === 4);
  assert.ok(shown.length, 'the form receives updates while writes continue');
  reads[3]!();
  await until(() => shown.at(-1) === 4);
  assert.equal(reads.length, 4);
});

test('a view cannot read or render from a partial subscription while another required scope awaits approval', async () => {
  const client = connect();
  let active = false;
  client.follow(form, { onReady: () => { active = true; } });
  await until(() => active);
  const events: string[] = [];
  fake.onStream = stream => stream.send('ready', { refused: [1] }, '3');
  const view = client.mount({ scopes: [scope, { name: 'case', key: ada }] }, {
    read: async () => events.push('read'),
    onData: () => events.push('data'),
    onChanged: () => events.push('changed'),
    onMessage: () => events.push('message'),
    onRefused: () => events.push('refused'),
  });
  view.refresh();
  fake.lastStream.send('changed', { scope: scope.name, key: ada }, '2');
  fake.lastStream.send('message', { type: 'notice', data: {} }, '3');
  await until(() => events.includes('refused'));
  assert.deepEqual(events, ['refused']);
});

test('async message failures are reported without delaying the next event or another view', async () => {
  const client = connect();
  const first = new Error('follow'), second = new Error('mount');
  let release = () => {}, ready = 0;
  const waitForPage = new Promise<void>(resolve => { release = resolve; });
  const messages: string[] = [];
  client.follow({ messages: true }, {
    onReady: () => ready++,
    onMessage: async message => {
      if (message.type === 'slow') { await waitForPage; throw first; }
    },
  });
  client.mount({ messages: true }, {
    onReady: () => ready++,
    onMessage: async message => {
      messages.push(message.type);
      if (message.type === 'slow') { await waitForPage; throw second; }
    },
  });
  await until(() => ready === 2);
  for (const type of ['slow', 'next']) fake.lastStream.send('message', { type, data: {} });
  await until(() => messages.length === 2);
  assert.deepEqual(messages, ['slow', 'next']);
  release();
  await until(() => reported.length === 2);
  assert.deepEqual(reported, [first, second]);
});

test('a throwing error handler cannot lose a refresh queued during a failed read', async () => {
  const error = new Error('render');
  let fail!: () => void, reads = 0, shown = 0;
  const view = connect().mount(form, {
    async read() {
      if (++reads === 1) await new Promise<void>((_, reject) => { fail = () => reject(new Error('offline')); });
      return reads;
    },
    onError() { throw error; },
    onData(value) { shown = value; },
  });
  await until(() => reads === 1);
  view.refresh();
  fail();
  await until(() => shown === 2);
  assert.deepEqual(reported, [error]);
});

test('async render failures reach onError and errors from that handler are reported once', async () => {
  const render = new Error('render'), read = new Error('read'), handler = new Error('handler');
  const errors: unknown[] = [];
  let reads = 0;
  const view = connect().mount(form, {
    async read() {
      if (++reads === 2) throw read;
      return reads;
    },
    async onData() { throw render; },
    async onError(error) { errors.push(error); throw handler; },
  });
  await until(() => reported.length === 1);
  view.refresh();
  await until(() => reported.length === 2);
  assert.deepEqual(errors, [render, read]);
  assert.deepEqual(reported, [handler, handler]);
});

test('async job notifications report failures without changing job completion', async () => {
  const client = connect();
  const stateError = new Error('job state'), followError = new Error('job update');
  fake.jobs.set(ada, { id: ada, state: 'succeeded', version: 1 });
  client.follow({ jobs: [ada] }, { onJob: async () => { throw followError; } });
  const finished = await client.job(ada).finished(async () => { throw stateError; });
  assert.equal(finished.state, 'succeeded');
  await until(() => reported.length === 2);
  assert.deepEqual(reported, [followError, stateError]);
});

test('async error handlers still report their own failure when a session ends', async () => {
  const client = connect();
  const end = new Error('end'), fallback = new Error('fallback');
  const first = client.mount(form, { async onEnd() { throw end; } });
  const second = client.mount(form, { async onError() { throw fallback; } });
  await until(() => fake.streams.length);
  client.endSession();
  assert.ok(first.signal.aborted && second.signal.aborted);
  await until(() => reported.length === 2);
  assert.deepEqual(reported, [end, fallback]);
});

test('a view decides which events start a read, also those of a shared state', async () => {
  let reads = 0, own = false, changed = 0, states = 0;
  const view = connect().mount(form, {
    read: async () => ++reads,
    shouldRead: change => 'name' in change ? change.name === 'draft' : !own,
    onChanged: () => changed++,
    onState: () => states++,
  });
  await until(() => reads === 1);
  const state = (name: string) => fake.lastStream.send('state', { name, scope: scope.name, key: ada });
  const change = () => fake.lastStream.send('changed', { scope: scope.name, key: ada });
  state('typing');
  await until(() => states === 1);
  own = true;
  change();
  await until(() => changed === 1);
  await wait(20);
  assert.equal(reads, 1);
  own = false;
  view.refresh();
  await until(() => reads === 2);
  state('draft');
  await until(() => reads === 3);
  change();
  await until(() => reads === 4);
  view.close();
});

const changed = () => fake.lastStream.send('changed', { scope: scope.name, key: ada });

test('two failed reads and then a good one give the data without a new event', async () => {
  Object.assign(times, { reconnect: 20, reconnectMost: 40 });
  const errors: unknown[] = [], shown: number[] = [];
  let attempts = 0;
  fake.operations['read'] = () => ++attempts < 3 ? problem(503, 'unavailable') : { json: attempts };
  const client = connect();
  client.mount(form, {
    retryRead: true,
    read: signal => client.run<number>('read', {}, { signal }),
    onData: value => shown.push(value!),
    onError: error => errors.push((error as PortaqorError).code),
  });
  await until(() => shown.length);
  assert.deepEqual([shown, errors, attempts], [[3], ['unavailable', 'unavailable'], 3]);
  await wait(100);
  assert.equal(attempts, 3);
});

test('a refused read, and without the option any failed read, waits for the next event', async () => {
  Object.assign(times, { reconnect: 5, reconnectMost: 10 });
  let refused = 0, passing = 0;
  fake.operations['refused'] = () => { refused++; return problem(403, 'denied'); };
  fake.operations['passing'] = () => { passing++; return problem(503, 'unavailable'); };
  const client = connect();
  const errors: unknown[] = [];
  const onError = (error: unknown) => errors.push(error);
  client.mount(form, { retryRead: true, read: signal => client.run('refused', {}, { signal }), onError });
  client.mount(form, { read: signal => client.run('passing', {}, { signal }), onError });
  await until(() => errors.length === 2);
  await wait(80);
  assert.deepEqual([refused, passing], [1, 1]);
  changed();
  await until(() => refused === 2 && passing === 2);
});

test('a waiting time of the server and a longer outage delay the repetition, and a refresh does not wait', async () => {
  let attempts = 0;
  const shown: number[] = [];
  const view = connect().mount(form, {
    retryRead: true,
    read: async () => {
      if (++attempts === 1) throw new PortaqorError('limited', 'Slow down.', { retryAfter: 60 });
      return attempts;
    },
    onData: value => shown.push(value),
    onError: () => {},
  });
  await until(() => attempts === 1);
  changed();
  await wait(60);
  assert.equal(attempts, 1);
  view.refresh();
  await until(() => shown.length);
  assert.deepEqual(shown, [2]);
});

test('20 events in five units of time with an interval of three give at most three reads and the last state', async () => {
  const unit = 40;
  let state = 0, reads = 0;
  const shown: number[] = [];
  connect().mount(form, {
    minInterval: () => 3 * unit / 1000,
    read: async () => { reads++; return state; },
    onData: value => shown.push(value),
  });
  await until(() => shown.length);
  const [before, started] = [reads, performance.now()];
  for (let i = 1; i <= 20; i++) {
    state = i;
    changed();
    await wait(Math.max(0, started + i * unit / 4 - performance.now()));
  }
  await until(() => shown.at(-1) === 20);
  await wait(4 * unit);
  assert.ok(reads - before <= 3, `${reads - before} reads`);
  assert.equal(shown.at(-1), 20);
});

test('a page that is closed or paused during the wait reads nothing more', async () => {
  let reads = 0;
  const view = connect().mount(form, { minInterval: 0.05, read: async () => ++reads });
  await until(() => reads === 1);
  changed();
  await wait(20);
  view.close();
  await wait(60);
  assert.equal(reads, 1);
  assert.deepEqual(reported, []);
});

test('the latest value runs next: calls during a slow one become a single call with the newest value', async () => {
  const view = connect().mount(form, {});
  const values: string[] = [];
  let release = () => {};
  const save = async (value: string) => {
    values.push(value);
    if (values.length === 1) await new Promise<void>(resolve => { release = resolve; });
    return value.toUpperCase();
  };
  const first = view.latest('draft', 'a', save);
  await until(() => values.length === 1);
  const later = ['b', 'c', 'd'].map(value => view.latest('draft', value, save));
  await wait(10);
  assert.deepEqual(values, ['a']);
  // Another name does not wait.
  assert.equal(await view.latest('typing', 'x', async value => value), 'x');
  release();
  assert.equal(await first, 'A');
  assert.deepEqual(await Promise.all(later), ['D', 'D', 'D']);
  assert.deepEqual(values, ['a', 'd']);
  assert.equal(await view.latest('draft', 'e', save), 'E');
});

test('a failed call does not stop the latest value, and closing the view does', async () => {
  const view = connect().mount(form, {});
  const failed = view.latest('draft', 1, async () => { throw new Error('offline'); });
  const next = new Promise(resolve => setTimeout(resolve)).then(() => view.latest('draft', 2, async value => value));
  await assert.rejects(failed, /offline/);
  assert.equal(await next, 2);
  let signal: AbortSignal | undefined;
  const hanging = view.latest('draft', 3, (_, given) => { signal = given; return new Promise(() => {}); });
  await until(() => signal);
  let ran = false;
  const never = view.latest('draft', 4, async () => { ran = true; });
  view.close();
  await assert.rejects(hanging);
  await assert.rejects(never);
  await assert.rejects(view.latest('draft', 5, async () => { ran = true; }));
  assert.ok(signal!.aborted);
  assert.equal(ran, false);
});

test('state and presence both refresh a mounted snapshot and can be filtered separately', async () => {
  let reads = 0, filtered = 0, heard = 0;
  const client = connect();
  client.mount(form, { read: async () => ++reads });
  client.mount(form, {
    read: async () => ++filtered,
    shouldRead: (_, event) => event === 'presence',
    onPresence: () => heard++,
  });
  await until(() => reads && filtered);
  fake.publish('state', { scope: scope.name, key: ada, name: 'draft' });
  await until(() => reads === 2);
  assert.equal(filtered, 1);
  fake.publish('presence', { scope: scope.name, key: ada });
  await until(() => heard && reads === 3 && filtered === 2);
});

test('the interval callback gets the number of changes and returns seconds', async () => {
  const counts: number[] = [];
  let reads = 0;
  connect().mount(form, {
    minInterval: count => { counts.push(count); return 0.1; },
    read: async () => ++reads,
  });
  await until(() => reads);
  fake.lastStream.raw('event: changed\ndata: ' + JSON.stringify({ scope: scope.name, key: ada }) + '\n\n' +
    'event: presence\ndata: ' + JSON.stringify({ scope: scope.name, key: ada }) + '\n\n');
  await until(() => reads === 2);
  assert.deepEqual(counts, [0, 2]);
});

test('a reset cannot ignore Retry-After on a mounted read', async () => {
  let reads = 0, resets = 0;
  const view = connect().mount(form, {
    retryRead: true,
    read: async () => {
      if (++reads === 1) throw new PortaqorError('limited', 'Busy', { retryAfter: 60 });
    },
    onError: () => {},
    onReset: () => resets++,
  });
  await until(() => reads);
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => resets);
  await wait(25);
  assert.equal(reads, 1);
  view.close();
});

test('a burst of latest calls keeps the first and newest even in the same turn', async () => {
  const view = connect().mount(form, {});
  const ran: number[] = [];
  const save = async (value: number) => {
    ran.push(value);
    await wait(5);
    return value;
  };
  const results = await Promise.all([1, 2, 3].map(value => view.latest('draft', value, save)));
  assert.deepEqual(ran, [1, 3]);
  assert.deepEqual(results, [1, 3, 3]);
});

test('a constant and a callback use the same fractional seconds between read starts', async () => {
  const starts = [[], []] as [number[], number[]];
  const client = connect();
  [0.4, () => 0.4].forEach((minInterval, i) => client.mount(form, {
    minInterval, read: async () => starts[i]!.push(performance.now()),
  }));
  await until(() => starts.every(times => times.length === 1));
  await wait(150);
  changed();
  await until(() => starts.every(times => times.length === 2));
  for (const [first, second] of starts) assert.ok(second! - first! >= 395, `only ${second! - first!}ms between starts`);
});
