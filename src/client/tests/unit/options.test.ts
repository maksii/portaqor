import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ClientOptions, TabStorage } from '../../src/index.ts';
import { sessionKey } from '../../src/tabs.ts';
import { TokenSource } from '../../src/token.ts';
import { times } from '../../src/time.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, input, navigation, setup, show, signIn, until } from './page.ts';

setup();

const scope = { scopes: [{ name: 'case', key: ada }] };

function tab() {
  const values = new Map<string, string>();
  const storage: TabStorage = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => { values.set(key, value); },
    removeItem: key => { values.delete(key); },
  };
  return { values, storage: () => storage };
}

test('disabling queued writes still allows remembered jobs and never wakes the previous queue', async () => {
  const { storage: jobStorage, values } = tab();
  const first = connect({ jobStorage });
  await signIn(first);
  const write = first.queue('note');
  first.close();
  await write;
  const client = connect({ jobStorage, queueStorage: false });
  await assert.rejects(client.queue('other'), { code: 'invalid' });
  await client.startJob('report', {}, { remember: 'available' });
  assert.deepEqual(client.rememberedJobs(), ['available']);
  assert.ok([...values.values()].some(value => value.includes('note')));
  assert.equal(fake.callsTo('operations/note').length, 0);
  client.endSession();
  assert.equal(values.size, 0);
});

test('a queue can outlive a page while job handles remain only in memory', async () => {
  const { storage: queueStorage, values } = tab();
  const first = connect({ queueStorage });
  const job = await first.startJob('report', {}, { remember: 'sensitive' });
  const write = first.queue('note', { text: 'keep' });
  assert.ok([...values.values()].some(value => value.includes('keep')));
  assert.ok(!JSON.stringify([...values]).includes(job.id));
  first.close();
  await write;
  fake.operations['note'] = () => ({ json: true });
  const next = connect({ queueStorage });
  assert.deepEqual(next.rememberedJobs(), []);
  await until(() => !values.size);
  assert.equal(fake.callsTo('operations/note').length, 1);
});

test('an explicit queue store does not expose a draft to the queue store or a queued input to the draft store', async () => {
  const jobs = tab(), queue = tab();
  const client = connect({ jobStorage: jobs.storage, queueStorage: queue.storage });
  await client.tabStore('form').set('draft');
  fake.operations['note'] = () => ({ hang: true });
  await client.queue('note', { text: 'pending' });
  assert.ok(!JSON.stringify([...jobs.values]).includes('pending'));
  assert.ok(!JSON.stringify([...queue.values]).includes('draft'));
  assert.ok(JSON.stringify([...queue.values]).includes('pending'));
  client.endSession();
  assert.equal(jobs.values.size + queue.values.size, 0);
});

test('the default keeps saved names private before sign-in and still allows explicit lookup by the owner', async () => {
  const { storage: jobStorage } = tab();
  const options = { jobStorage };
  const first = connect(options);
  const job = await first.startJob('report', {}, { remember: 'name' });
  first.close();
  const next = connect(options);
  assert.deepEqual(next.rememberedJobs(), []);
  assert.equal(fake.tokenRequests.length, 1);
  assert.equal((await next.resumeJob('name'))?.id, job.id);
  assert.deepEqual(next.rememberedJobs(), ['name']);
  next.close();
  fake.user = bram;
  const other = connect(options);
  const before = fake.tokenRequests.length;
  assert.equal(await other.resumeJob('unused'), undefined);
  assert.equal(fake.tokenRequests.length, before + 1);
  assert.equal(await other.resumeJob('name'), undefined);
  assert.deepEqual(other.rememberedJobs(), []);
});

test('anonymous sign-in hints trigger a cross-tab recheck without publishing a subject or looping', async t => {
  const messages = t.mock.method(BroadcastChannel.prototype, 'postMessage');
  const first = connect({ tabSyncUserId: false });
  let changed = false;
  first.addEventListener('otheruser', () => { changed = true; });
  await signIn(first);
  fake.user = bram;
  await signIn(connect({ tabSyncUserId: false }));
  await until(() => changed);
  assert.deepEqual(messages.mock.calls.map(call => call.arguments[0]), [{ user: null }, { user: null }]);
  assert.equal(fake.tokenRequests.length, 3);
});

test('anonymous invalidation during initial sign-in cannot retarget an outstanding write', async t => {
  const compared = t.mock.method(TokenSource.prototype, 'compare');
  const channel = new BroadcastChannel(sessionKey('portaqor.session', fake.apiUrl + '/v1/customers',
    { clientId: 'portaqor', site: 'customers', url: fake.apiUrl, tokenProvider: fake.tokenProvider }));
  t.after(() => channel.close());
  let finish = () => {}, attempts = 0;
  const client = connect({ tabSyncUserId: false, tokenProvider: async () => {
    if (++attempts === 1) return new Promise<string>(resolve => { finish = () => resolve(fake.token(ada, new URLSearchParams({ client_id: 'portaqor' }))); });
    return fake.token(bram, new URLSearchParams({ client_id: 'portaqor' }));
  } });
  fake.operations['save'] = () => ({ json: true });
  const write = assert.rejects(client.run('save'), { code: 'other_user' });
  await until(() => attempts === 1);
  channel.postMessage({ user: null });
  await until(() => compared.mock.callCount() > 0);
  finish();
  await write;
  assert.equal(fake.calls.length, 0);
});

test('a later anonymous hint supersedes an account check already in flight', async t => {
  const compared = t.mock.method(TokenSource.prototype, 'compare');
  const channel = new BroadcastChannel(sessionKey('portaqor.session', fake.apiUrl + '/v1/customers',
    { clientId: 'portaqor', site: 'customers', url: fake.apiUrl, tokenProvider: fake.tokenProvider }));
  t.after(() => channel.close());
  let stale: AbortSignal | undefined;
  let attempts = 0;
  const client = connect({ tabSyncUserId: false, tokenProvider: async ({ signal }) => {
    if (++attempts === 2) {
      stale = signal;
      return new Promise<string>(() => {});
    }
    return fake.token(attempts === 1 ? ada : bram, new URLSearchParams({ client_id: 'portaqor' }));
  } });
  await signIn(client);
  channel.postMessage({ user: null });
  await until(() => stale);
  channel.postMessage({ user: null });
  await until(() => compared.mock.callCount() === 2);
  assert.ok(stale?.aborted);
  await assert.rejects(client.run('save'), { code: 'other_user' });
  assert.equal(fake.calls.length, 0);
});

test('transport retry can be disabled or restored per call, with uncertainty and the same key preserved', async () => {
  const client = connect({ retry: false });
  let calls = 0;
  fake.operations['save'] = () => ++calls % 2 ? { drop: true } : { json: 42 };
  await assert.rejects(client.run('save'), { code: 'network', outcome: 'unknown' });
  assert.equal(await client.run('save'), 42);
  assert.equal(fake.calls[0]!.headers['idempotency-key'], fake.calls[1]!.headers['idempotency-key']);
  assert.equal(await client.run('save', {}, { retry: true }), 42);
  fake.operations['save'] = () => ++calls % 2 ? problem(409, 'in_progress') : { json: 0 };
  await assert.rejects(connect().run('save', {}, { retry: false }), { code: 'in_progress', outcome: 'unknown' });
  assert.equal(calls, 5);
});

test('idle duration and the active job exception are chosen per client', async t => {
  let later = 0;
  const clock = Date.now;
  t.mock.method(Date, 'now', () => clock() + later);
  const client = connect({ idleAfter: 2, jobKeepsActive: false });
  const normal = connect();
  fake.jobs.set(ada, { id: ada, state: 'running', version: 1 });
  let ready = false;
  client.follow({ jobs: [ada] }, { onJob() { ready = true; } });
  await until(() => ready);
  later = 70_000;
  fake.lifetime = 2;
  fake.expireTokens();
  fake.operations['read'] = () => ({ json: true });
  await assert.rejects(client.run('read'), { code: 'idle' });
  assert.equal(await normal.run('read'), true);
  input();
  assert.equal(await client.run('read'), true);
});

test('a private page can leave even a counted scope immediately when hidden and refresh on return', async () => {
  fake.onStream = stream => stream.send('ready', { present: true, refused: [] }, '1');
  const modes: string[] = [];
  let reads = 0;
  connect({ hiddenAfter: 0 }).mount(scope, {
    onMode: mode => modes.push(mode), read: async () => ++reads,
  });
  await until(() => reads === 1);
  show('hidden');
  assert.equal(modes.at(-1), 'paused');
  await until(() => fake.lastStream.closed);
  show('visible');
  await until(() => reads === 2);
  assert.equal(fake.streams.length, 2);
});

test('a view can close in the back-forward cache while its sibling resumes', async () => {
  const client = connect();
  const closed = client.mount(scope, { restore: false });
  let reads = 0;
  const retained = client.mount(scope, { read: async () => ++reads });
  await until(() => reads === 1);
  navigation('pagehide');
  assert.equal(closed.signal.aborted, true);
  navigation('pageshow');
  await until(() => reads === 2);
  assert.equal(retained.signal.aborted, false);
});

test('a polling client starts without a stream and uses separate visible and hidden intervals', async t => {
  const timers = t.mock.method(globalThis, 'setTimeout');
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], present: true } });
  const modes: string[] = [];
  const client = connect({ liveTransport: 'poll', pollInterval: 4, hiddenPollInterval: 9, hiddenAfter: 0, keepPresenceWhenHidden: true });
  client.follow(scope, { onMode: mode => modes.push(mode) });
  await until(() => modes.length);
  assert.deepEqual(modes, ['polling']);
  assert.ok(timers.mock.calls.some(call => call.arguments[1] === 4000));
  show('hidden');
  // A new topic starts the next poll immediately while presence keeps the hidden connection alive.
  client.follow({ scopes: [{ name: 'case', key: bram }] }, {});
  await until(() => timers.mock.calls.some(call => call.arguments[1] === 9000));
  assert.equal(fake.streams.length, 0);
  assert.ok(fake.callsTo('events').some(call => call.headers['accept'] === 'application/json; presence=2'));
});

test('short leases limit even a long custom background polling interval', async t => {
  const timers = t.mock.method(globalThis, 'setTimeout');
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], present: true, shortLease: true } });
  let ready = false;
  const client = connect({ liveTransport: 'poll', hiddenPollInterval: 60, hiddenAfter: 0, keepPresenceWhenHidden: true });
  client.follow(scope, { onReady: () => { ready = true; } });
  await until(() => ready);
  show('hidden');
  let start: number | undefined;
  client.follow({ scopes: [{ name: 'case', key: bram }] }, { onReady: () => { start = timers.mock.callCount(); } });
  await until(() => start !== undefined && timers.mock.calls.slice(start).some(call => call.arguments[1]! >= 5000));
  assert.ok(fake.callsTo('events').some(call => call.headers['accept'] === 'application/json; presence=2'));
  const renew = timers.mock.calls.slice(start).find(call => call.arguments[1]! >= 5000);
  assert.ok(renew!.arguments[1]! <= 15_000);
});

test('pausing a polling visit holds presence details until the page is visible again', async t => {
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], present: true, page: bram } });
  let ready = false;
  const client = connect({ liveTransport: 'poll', hiddenAfter: 0, keepPresenceWhenHidden: false });
  const view = client.follow(scope, { onReady: () => { ready = true; } });
  await until(() => ready);
  show('hidden');
  await new Promise(resolve => setImmediate(resolve));
  const requests = t.mock.method(globalThis, 'fetch');
  view.setPresence({ activity: 'editing' });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(requests.mock.callCount(), 0);
  show('visible');
  await until(() => fake.callsTo('presence').length === 1);
  assert.equal(fake.callsTo('events').length, 2);
});

test('a stream-only client reports an unavailable stream without opening a poll', async () => {
  times.poll = 20;
  fake.onOpen = call => call.headers['accept'] === 'text/event-stream' ? problem(429, 'limited') : undefined as never;
  const modes: string[] = [];
  connect({ liveTransport: 'stream' }).follow(scope, { onMode: mode => modes.push(mode) });
  await until(() => fake.callsTo('events').length >= 2);
  assert.deepEqual(modes, ['connecting']);
  assert.ok(fake.callsTo('events').every(call => call.headers['accept'] === 'text/event-stream'));
});

test('invalid delivery, activity or privacy choices fail before connecting', () => {
  for (const option of [{ hiddenAfter: -1 }, { idleAfter: 0 }, { pollInterval: NaN }, { pollInterval: 0.01 },
    { pollInterval: 11 }, { hiddenPollInterval: 61 }, { pollInterval: 8, hiddenPollInterval: 5 },
    { tabSyncUserId: 1 }, { revealJobNamesBeforeSignIn: 'yes' }, { frameInput: 'no' }, { liveTransport: 'undecided' }, { queueStorage: true }]) {
    assert.throws(() => connect(option as Partial<ClientOptions>), { code: 'invalid' });
  }
});

test('suppressing details leaves other authorized views and incoming presence notices alone', async () => {
  fake.onStream = stream => stream.send('ready', { present: true, page: bram, refused: [] }, '1');
  const client = connect();
  let notices = 0;
  const privateView = client.mount({ ...scope, presenceDetails: false }, { onPresence: () => { notices++; } });
  const shared = client.follow(scope, {});
  const privateClient = connect({ presenceDetails: false });
  const denied = privateClient.follow({ ...scope, presenceDetails: true }, { onPresence: () => { notices++; } });
  privateView.setPresence({ activity: 'private' });
  denied.setPresence({ activity: 'private' });
  await until(() => fake.streams.length === 2);
  for (const stream of fake.streams) stream.send('presence', { scope: 'case', key: ada });
  await until(() => notices === 2);
  shared.setPresence({ activity: 'editing' });
  await until(() => fake.callsTo('presence').length > 0);
  assert.deepEqual(fake.callsTo('presence').map(call => call.json.scopes[0].details), [{ activity: 'editing' }]);
  assert.doesNotThrow(() => privateView.setPresence(1n), 'suppressed details must not even be serialized');
  shared.close();
  await until(() => fake.callsTo('presence').length === 2);
  assert.equal(fake.callsTo('presence')[1]?.json.scopes[0].details, null);
  assert.deepEqual(fake.callsTo('events').map(call => call.json.scopes), [scope.scopes, scope.scopes]);
});

test('each mounted view chooses its own number of remembered ordinary message keys', async () => {
  const client = connect();
  const seen: string[][] = [[], []];
  let done = false;
  seen.forEach((list, i) => client.mount(scope, {
    messageKey: message => String(message.data), messageKeyLimit: i + 1,
    onMessage(message) { list.push(String(message.data)); }, onChanged() { done = true; },
  }));
  await until(() => fake.streams.length);
  for (const data of ['A', 'A', 'B', 'A']) fake.lastStream.send('message', { type: 'update', data });
  fake.lastStream.send('changed', { scope: 'case', key: ada });
  await until(() => done);
  assert.deepEqual(seen, [['A', 'B', 'A'], ['A', 'B']]);
  assert.throws(() => client.mount(scope, { messageKeyLimit: 0 }), { code: 'invalid' });
});

test('malformed per-call and per-view privacy or retry settings cannot turn a feature on', async () => {
  const client = connect();
  const bad = 'false' as unknown as boolean;
  assert.throws(() => client.follow({ ...scope, presenceDetails: bad }, {}), { code: 'invalid' });
  assert.throws(() => client.mount(scope, { restore: bad }), { code: 'invalid' });
  await assert.rejects(client.run('save', {}, { retry: bad }), { code: 'invalid' });
  assert.equal(fake.calls.length, 0);
});

test('manual call retries do not prevent token replacement or the delivery of a queued write', async () => {
  const { storage: queueStorage } = tab();
  const client = connect({ retry: false, queueStorage });
  await signIn(client);
  fake.expireTokens();
  fake.operations['read'] = () => ({ json: true });
  assert.equal(await client.run('read'), true);
  assert.equal(fake.tokenRequests.length, 2);
  let attempts = 0;
  fake.operations['send'] = () => ++attempts === 1 ? { drop: true } : { json: true };
  await client.queue('send');
  await until(() => attempts === 2);
  const keys = fake.callsTo('operations/send').map(call => call.headers['idempotency-key']);
  assert.ok(keys[0]);
  assert.equal(keys[1], keys[0]);
});
