import assert from 'node:assert/strict';
import { test } from 'node:test';
import { times } from '../../src/time.ts';
import { ada, problem } from '../../testing/index.ts';
import { connect, fake, input, navigation, page, reported, setup, show, until, wait } from './page.ts';

setup();

function hold() {
  let resolve!: () => void;
  const promise = new Promise<void>(done => { resolve = done; });
  return { promise, resolve };
}

const type = 'case.deadline';
const scope = { name: 'case', key: ada };
const topics = { notifications: [type] };
const calls = () => fake.callsTo('notifications');
const reads = () => calls().filter(call => call.json.subscriptions);
const actions = (action: string) => calls().flatMap(call => call.json[action] ?? []);
const arrival = () => fake.lastStream.send('notice', {});
const make = () => ({ type, deliveryId: crypto.randomUUID(), lease: crypto.randomUUID(), data: { count: 4 } });
const reply = (notifications: object[] = [], leaseSeconds = 30) => ({ json: { notifications, leaseSeconds } });

test('normal subscriptions send no notification requests, and a visitor cannot opt in', async () => {
  const client = connect();
  let ready = false;
  client.follow({ messages: true }, { onReady: () => { ready = true; } });
  await until(() => ready);
  arrival();
  input('focus');
  await wait(30);
  assert.deepEqual(calls(), []);
  assert.throws(() => client.follow(topics, {}), { code: 'invalid' });
  assert.throws(() => client.mount(topics, {}), { code: 'invalid' });
  assert.throws(() => client.follow({ notifications: ['bad/path'] }, { onMessage() {} }), { code: 'invalid' });
  const visitor = connect({ clientId: undefined });
  const job = await visitor.startJob('case.report');
  assert.throws(() => visitor.follow({ ...topics, jobs: [job] }, { onMessage() {} }), { code: 'invalid' });
});

test('one claim covers matching subscribers and waits for asynchronous success before acknowledging', async () => {
  const client = connect();
  const gate = hold();
  const scoped = { ...make(), scope: scope.name, key: scope.key };
  const notices = [scoped];
  fake.onNotifications = () => reply(notices.splice(0));
  const seen: string[] = [];
  client.follow(topics, { onMessage: () => seen.push('unscoped') });
  const handles = { ...topics, scopes: [scope] };
  client.follow(handles, {
    async onMessage(message) {
      seen.push(message.deliveryId!);
      (message.data as { count: number }).count = 0;
      await gate.promise;
    },
  });
  client.mount(handles, { onMessage(message) { seen.push(String((message.data as { count: number }).count)); } });
  await until(() => seen.length === 2);
  assert.deepEqual(seen, [scoped.deliveryId, '4']);
  assert.deepEqual(reads()[0]?.json.subscriptions, [{ type }, { type, scope: scope.name, key: scope.key }]);
  assert.equal(reads().length, 1);
  assert.deepEqual(actions('acknowledge'), []);
  gate.resolve();
  await until(() => actions('acknowledge').length);
  assert.deepEqual(actions('acknowledge'), [scoped.lease]);
});

test('a late claim is released if focus or its last subscriber was lost before dispatch', async t => {
  let focused = false, delivered = 0;
  t.mock.method(page, 'hasFocus', () => focused);
  const items = [make(), make()];
  let gate = hold();
  fake.onNotifications = async call => {
    if (!call.json.subscriptions) return reply();
    await gate.promise;
    return reply([items[reads().length - 1]!]);
  };
  const subscription = connect().follow(topics, { onMessage() { delivered++; } });
  await until(() => fake.streams.length);
  await wait(25);
  assert.equal(calls().length, 0);
  focused = true;
  input('focus');
  await until(() => reads().length === 1);
  focused = false;
  input('blur');
  gate.resolve();
  await until(() => actions('release').length === 1);
  gate = hold();
  focused = true;
  input('focus');
  await until(() => reads().length === 2);
  subscription.close();
  gate.resolve();
  await until(() => actions('release').length === 2);
  assert.deepEqual(actions('release'), items.map(item => item.lease));
  assert.equal(delivered, 0);
});

test('a rejected handler releases the lease and only failed widgets retry the same delivery ID', async () => {
  const item = make(), next = { ...item, lease: crypto.randomUUID() };
  const pending = [item, next];
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 1) : []);
  const client = connect();
  const mistake = new Error('render');
  let done = 0, attempts = 0;
  client.follow(topics, { onMessage() { done++; } });
  client.mount(topics, {
    messageKey: message => message.deliveryId,
    async onMessage() { if (attempts++ === 0) throw mistake; },
  });
  await until(() => actions('release').length);
  arrival();
  await until(() => actions('acknowledge').length);
  assert.deepEqual(reported, [mistake]);
  assert.deepEqual(actions('release'), [item.lease]);
  assert.deepEqual(actions('acknowledge'), [next.lease]);
  assert.equal(done, 1);
  assert.equal(attempts, 2);
});

test('a slow handler keeps its lease and a failed acknowledgement is retried without invoking it again', async () => {
  const item = make(), pending = [item];
  const gate = hold();
  let attempts = 0;
  times.poll = 40;
  fake.onNotifications = call => {
    if (call.json.acknowledge && actions('acknowledge').length === 1) return problem(503, 'unavailable', {}, { 'Retry-After': '0' });
    return reply(call.json.subscriptions ? pending.splice(0) : [], 1);
  };
  connect().follow(topics, { async onMessage() { attempts++; await gate.promise; } });
  await until(() => actions('renew').includes(item.lease));
  assert.deepEqual(actions('acknowledge'), []);
  gate.resolve();
  await until(() => actions('acknowledge').length === 2);
  assert.deepEqual(actions('acknowledge'), [item.lease, item.lease]);
  assert.equal(attempts, 1);
});

test('only active pages read, and notices during a read coalesce into one follow-up', async () => {
  const gate = hold();
  fake.onNotifications = async () => { await gate.promise; return reply(); };
  const client = connect();
  show('hidden');
  client.follow(topics, { onMessage() {} });
  await until(() => fake.streams.length);
  await wait(25);
  assert.equal(calls().length, 0);
  show('visible');
  await until(() => reads().length === 1);
  for (let i = 0; i < 10; i++) arrival();
  await wait(25);
  assert.equal(reads().length, 1);
  gate.resolve();
  await until(() => reads().length === 2);
  input('offline');
  arrival();
  await wait(35);
  assert.equal(reads().length, 2);
  input('online');
  await until(() => reads().length === 3);
  navigation('pagehide');
  await until(() => fake.lastStream.closed);
  input('focus');
  await wait(35);
  assert.equal(reads().length, 3);
  navigation('pageshow');
  await until(() => reads().length === 4);
  client.close();
  input('focus');
  await wait(25);
  assert.equal(reads().length, 4);
});

test('notification requests split at 50 subscriptions and a full page drains before the next hint', async () => {
  const scopeNames = Array.from({ length: 50 }, (_, i) => ({ name: 'case', key: String(i) }));
  const items = Array.from({ length: 9 }, make);
  const expected = items.map(item => item.deliveryId);
  fake.onNotifications = call => reply(call.json.subscriptions ? items.splice(0, 8) : []);
  const seen: string[] = [];
  connect().follow({ ...topics, scopes: scopeNames }, { onMessage: message => seen.push(message.deliveryId!) });
  await until(() => actions('acknowledge').length === 9);
  assert.deepEqual(seen, expected);
  assert.ok(reads().every(call => call.json.subscriptions.length <= 50));
  assert.equal(new Set(reads().flatMap(call => call.json.subscriptions.map((sub: object) => JSON.stringify(sub)))).size, 51);
});

test('a throwing handler getter does not strand a lease or block other views', async () => {
  const item = make();
  fake.onNotifications = call => reply(call.json.subscriptions ? [item] : []);
  const client = connect();
  let active = false, delivered = 0;
  const error = new Error('gone');
  client.follow(topics, {
    onReady() { active = true; },
    get onMessage() {
      if (active) throw error;
      return () => {};
    },
  });
  client.follow(topics, { onMessage() { delivered++; } });
  await until(() => actions('release').length);
  assert.deepEqual(reported, [error]);
  assert.equal(delivered, 1);
  assert.deepEqual(actions('acknowledge'), []);
});

test('two full pages of failures leave room for the next notification without an immediate claim and release loop', async () => {
  const failures = Array.from({ length: 16 }, make);
  const next = make();
  let seen = 0;
  fake.onNotifications = call => {
    if (!call.json.subscriptions) return reply();
    if (reads().length <= 2) return reply(failures.slice((reads().length - 1) * 8, reads().length * 8));
    if (call.json.release?.length) return reply(failures.slice(0, 8));
    return reply(reads().length === 3 ? [next] : []);
  };
  connect().follow(topics, { onMessage(message) {
    if (message.deliveryId !== next.deliveryId) throw new Error('later');
    seen++;
  } });
  await until(() => actions('release').length >= 16);
  await wait(35);
  assert.equal(seen, 1);
  assert.equal(reads().length, 3);
  assert.deepEqual(actions('acknowledge'), [next.lease]);
});

test('an answer delayed past lease expiry while the computer sleeps cannot deliver stale data', async t => {
  const before = Date.now;
  let elapsed = 0;
  t.mock.method(Date, 'now', () => before() + elapsed);
  const stale = make();
  const fresh = make();
  const seen: string[] = [];
  fake.onNotifications = call => {
    if (!call.json.subscriptions) return reply();
    if (!elapsed) { elapsed = 31_000; return reply([stale]); }
    return reply([fresh]);
  };
  connect().follow(topics, { onMessage: message => seen.push(message.deliveryId!) });
  await until(() => actions('acknowledge').length);
  assert.deepEqual(seen, [fresh.deliveryId]);
  assert.deepEqual(actions('acknowledge'), [fresh.lease]);
});

test('a pending handler cannot extend a lease after losing focus or being unmounted', async t => {
  const item = make();
  let focused = true, started = false;
  t.mock.method(page, 'hasFocus', () => focused);
  fake.onNotifications = call => reply(call.json.subscriptions ? [item] : [], 1);
  const view = connect().mount(topics, { async onMessage() { started = true; await new Promise(() => {}); } });
  await until(() => started);
  focused = false;
  input('blur');
  await wait(400);
  assert.deepEqual(actions('renew'), []);
  view.close();
  await until(() => actions('release').length);
  assert.deepEqual(actions('release'), [item.lease]);
});

test('a replacement lease for work still running only acknowledges the latest attempt', async () => {
  const item = make();
  const next = { ...item, lease: crypto.randomUUID() };
  const pending = [item, next];
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 1) : []);
  const gate = hold();
  let started = 0;
  const handler = async () => { started++; await gate.promise; };
  const client = connect();
  client.follow(topics, { onMessage: handler });
  client.follow(topics, { onMessage: handler });
  await until(() => started);
  arrival();
  await until(() => reads().length === 2);
  await wait(20);
  gate.resolve();
  await until(() => actions('acknowledge').length);
  assert.equal(started, 1);
  assert.deepEqual(actions('acknowledge'), [next.lease]);
});

test('a replacement lease waits for existing work and includes newly mounted handlers', async () => {
  const first = make(), next = { ...first, lease: crypto.randomUUID() };
  const pending = [first, next], gate = hold();
  const client = connect();
  const error = new Error('render');
  let started = 0;
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 1) : []);
  client.follow(topics, { async onMessage() { started++; await gate.promise; } });
  await until(() => started);
  client.mount(topics, { onMessage() { throw error; } });
  await until(() => reported.length || started > 1);
  assert.deepEqual(actions('release'), []);
  gate.resolve();
  await until(() => actions('release').length || actions('acknowledge').length);
  assert.equal(started, 1);
  assert.deepEqual(reported, [error]);
  assert.deepEqual(actions('release'), [next.lease]);
  assert.deepEqual(actions('acknowledge'), []);
});

test('a session ending during a claim cannot present or settle that notification', async () => {
  const gate = hold();
  fake.onNotifications = async () => { await gate.promise; return reply([make()]); };
  let delivered = false;
  const client = connect();
  client.follow(topics, { onMessage() { delivered = true; } });
  await until(() => reads().length);
  client.endSession();
  gate.resolve();
  input('focus');
  await wait(30);
  assert.equal(delivered, false);
  assert.equal(calls().length, 1);
});

test('one callback shared across mounts and direct followers runs once per matching active delivery', async () => {
  const client = connect();
  const first = { ...make(), scope: scope.name, key: scope.key };
  const second = { ...make(), scope: scope.name, key: 'other' };
  const pending = [first, second];
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0) : []);
  const shared: string[] = [], independent: string[] = [];
  const onMessage = (message: { key?: string }) => shared.push(message.key!);
  const own = { ...topics, scopes: [scope] };
  client.follow(own, { onMessage });
  client.mount(own, { onMessage, messageKey: () => 'same' });
  client.mount(own, { onMessage });
  client.mount(own, { onMessage: message => independent.push(message.key!) });
  client.mount({ ...topics, scopes: [{ ...scope, key: second.key }] }, { onMessage });
  await until(() => actions('acknowledge').length === 2);
  assert.deepEqual(shared, [scope.key, second.key]);
  assert.deepEqual(independent, [scope.key]);
});

test('focus loss between callbacks releases the delivery and only the skipped callback needs a retry', async t => {
  let focused = true;
  t.mock.method(page, 'hasFocus', () => focused);
  const item = make(), next = { ...item, lease: crypto.randomUUID() };
  const pending = [item, next];
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 1) : []);
  const client = connect();
  const seen: string[] = [];
  client.follow(topics, { onMessage() {
    seen.push('first');
    focused = false;
    input('blur');
  } });
  client.follow(topics, { onMessage() { seen.push('second'); } });
  await until(() => actions('release').length || actions('acknowledge').length);
  assert.deepEqual(seen, ['first']);
  assert.deepEqual(actions('release'), [item.lease]);
  focused = true;
  input('focus');
  await until(() => actions('acknowledge').length);
  assert.deepEqual(seen, ['first', 'second']);
  assert.deepEqual(actions('acknowledge'), [next.lease]);
});

test('one shared callback keeps its lease while another matching view remains mounted', async () => {
  const item = make();
  const pending = [item, { ...item, lease: crypto.randomUUID() }];
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 1) : []);
  const client = connect();
  const gate = hold();
  let started = 0;
  const onMessage = async () => { started++; await gate.promise; };
  const first = client.mount(topics, { onMessage });
  client.mount(topics, { onMessage });
  await until(() => started);
  first.close();
  await wait(35);
  assert.deepEqual(actions('release'), []);
  assert.deepEqual(actions('acknowledge'), []);
  gate.resolve();
  await until(() => actions('acknowledge').length);
  assert.deepEqual(actions('acknowledge'), [item.lease]);
  assert.equal(started, 1);
});

test('later batches and full-page retries exclude types unmounted during a claim', async () => {
  const gate = hold();
  const client = connect();
  const first = client.follow({ notifications: Array.from({ length: 51 }, (_, i) => 'type' + i) }, { onMessage() {} });
  client.follow(topics, { onMessage() {} });
  fake.onNotifications = async call => {
    if (!call.json.subscriptions || reads().length > 1) return reply();
    await gate.promise;
    return reply(Array.from({ length: 8 }, () => ({ ...make(), type: 'type0' })));
  };
  await until(() => reads().length);
  first.close();
  gate.resolve();
  await until(() => actions('release').length === 8);
  assert.deepEqual(reads().slice(1).map(call => call.json.subscriptions), [[{ type }]]);
});

for (const interruption of ['blur', 'unmount']) {
  test(`a token retry does not claim after ${interruption}, and reconnect still checks for pending alerts`, async t => {
    const gate = hold();
    let focused = true, seen = 0;
    t.mock.method(page, 'hasFocus', () => focused);
    const client = connect();
    const item = make();
    const pending = [item];
    fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0) : []);
    const view = client.mount(topics, {
      onReady() {
        fake.expireTokens();
        fake.tokenAnswer = async () => { await gate.promise; return undefined; };
      },
      onMessage() { seen++; },
    });
    await until(() => fake.tokenRequests.length === 2);
    if (interruption === 'blur') {
      focused = false;
      input('blur');
    } else view.close();
    gate.resolve();
    await wait(50);
    assert.equal(fake.refusedTokens, 1);
    assert.equal(reads().length, 1);
    assert.equal(seen, 0);
    if (interruption === 'blur') {
      focused = true;
      fake.lastStream.end('time');
    } else client.follow(topics, { onMessage() { seen++; } });
    await until(() => actions('acknowledge').length);
    assert.equal(seen, 1);
    assert.deepEqual(actions('acknowledge'), [item.lease]);
  });
}

test('a later mount sharing a running callback can keep it alive when the original leaves', async () => {
  const item = make();
  const gate = hold();
  let started = 0;
  let leased = false;
  fake.onNotifications = call => {
    if (call.json.release) leased = false;
    if (leased || !call.json.subscriptions) return reply();
    leased = true;
    return reply([item]);
  };
  const client = connect();
  const onMessage = async () => { started++; await gate.promise; };
  const first = client.mount(topics, { onMessage });
  await until(() => started);
  client.mount(topics, { onMessage });
  await until(() => reads().length === 2);
  first.close();
  await wait(25);
  arrival();
  await until(() => reads().length >= 3);
  gate.resolve();
  await until(() => actions('acknowledge').length);
  assert.deepEqual(actions('release'), []);
  assert.equal(started, 1);
});

test('slow deliveries cap outstanding claims and keep renewing until there is room for another page', async () => {
  const pending = Array.from({ length: 69 }, make);
  const first = hold(), rest = hold(), more = hold();
  fake.onNotifications = call => reply(call.json.subscriptions ? pending.splice(0, 8) : [], 1);
  let started = 0;
  connect().follow(topics, { async onMessage() {
    started++;
    await (started === 1 ? first : started <= 32 ? rest : more).promise;
  } });
  await until(() => actions('renew').length >= 32);
  assert.equal(started, 32);
  assert.equal(reads().length, 4);
  first.resolve();
  await until(() => actions('acknowledge').length === 1);
  assert.equal(reads().length, 4);
  // A full page must continue on its own as soon as the backlog clears.
  rest.resolve();
  await until(() => started >= 64);
  arrival();
  await until(() => actions('renew').length >= 64);
  assert.equal(started, 64);
  assert.equal(reads().length, 8);
  more.resolve();
  await until(() => actions('acknowledge').length === 69);
  assert.equal(started, 69);
});

test('a completed delivery can retry its acknowledgement after its last view closes', async () => {
  const item = make();
  const confirmed: string[] = [];
  fake.onNotifications = call => {
    if (call.json.subscriptions) return reply([item]);
    confirmed.push(...call.json.acknowledge);
    return reply();
  };
  const view = connect().mount(topics, { onMessage() {
    fake.expireTokens();
    view.close();
  } });
  await until(() => confirmed.length);
  assert.equal(fake.refusedTokens, 1);
  assert.deepEqual(confirmed, [item.lease]);
  assert.equal(reads().length, 1);
});

test('a different widget cannot keep a renewal alive while the token is being refreshed', async () => {
  const item = make(), gate = hold();
  const renewed: string[] = [];
  fake.onNotifications = call => {
    renewed.push(...(call.json.renew ?? []));
    return reply(call.json.subscriptions && reads().length === 1 ? [item] : [], 1);
  };
  const client = connect();
  const owner = client.mount(topics, { async onMessage() {
    fake.expireTokens();
    fake.tokenAnswer = async () => { await gate.promise; return undefined; };
    await new Promise(() => {});
  } });
  client.mount({ notifications: ['other'] }, { onMessage() {} });
  await until(() => fake.tokenRequests.length === 2);
  owner.close();
  gate.resolve();
  await until(() => actions('release').includes(item.lease));
  assert.deepEqual(renewed, []);
});

test('after reaching capacity, busy filters give the next widget a turn', async () => {
  const client = connect();
  const gate = hold();
  const busy = Array.from({ length: 200 }, (_, i) => 'type' + i);
  let started = 0;
  fake.onNotifications = call => {
    const first = call.json.subscriptions?.[0]?.type;
    return reply(first && started < 32 ? Array.from({ length: 8 }, () => ({ ...make(), type: first })) : []);
  };
  client.follow({ notifications: busy }, { async onMessage() { started++; await gate.promise; } });
  client.mount(topics, { onMessage() {} });
  await until(() => started === 32);
  gate.resolve();
  await until(() => reads().length >= 5);
  assert.deepEqual(reads()[4]?.json.subscriptions[0], { type });
});

test('a blocking callback cannot dispatch the rest of an expired claim', async t => {
  const before = Date.now;
  let elapsed = 0;
  t.mock.method(Date, 'now', () => before() + elapsed);
  const items = [make(), make()];
  const seen: string[] = [];
  fake.onNotifications = call => reply(call.json.subscriptions ? items.splice(0) : []);
  const client = connect();
  client.follow(topics, { onMessage() { seen.push('first'); elapsed += 31_000; } });
  client.follow(topics, { onMessage() { seen.push('second'); } });
  await until(() => seen.length);
  assert.deepEqual(seen, ['first']);
});

test('refusing one scope releases pending work for it without cancelling the other scopes', async () => {
  const refused = { ...make(), scope: scope.name, key: scope.key };
  const allowed = { ...make(), scope: scope.name, key: 'other' };
  const items = [refused, allowed];
  fake.onNotifications = call => reply(call.json.subscriptions ? items.splice(0) : [], 1);
  let started = 0;
  const gate = hold();
  connect().follow({ ...topics, scopes: [scope, { ...scope, key: allowed.key }] }, {
    async onMessage() { started++; await gate.promise; },
  });
  await until(() => started === 2);
  fake.onStream = stream => stream.send('ready', { refused: [0] }, '2');
  fake.lastStream.end('time');
  await until(() => actions('renew').includes(allowed.lease));
  assert.deepEqual(actions('release'), [refused.lease]);
  assert.deepEqual(actions('renew'), [allowed.lease]);
  gate.resolve();
  await until(() => actions('acknowledge').length);
  assert.deepEqual(actions('acknowledge'), [allowed.lease]);
  assert.equal(started, 2);
});

test('job end notices arrive and are acknowledged once without following the jobs', async () => {
  const type = 'job.ended';
  const ends = ['succeeded', 'partly_succeeded', 'failed', 'cancelled', 'denied'].map(state => ({
    ...make(), type, data: { jobId: crypto.randomUUID(), type: 'report', state, record: { table: 'order', id: ada },
      code: state === 'failed' ? 'worker_lost' : null, reason: state === 'denied' ? 'access_lost' : null },
  }));
  const seen: unknown[] = [];
  let sent = false;
  fake.onNotifications = call => {
    if (!call.json.subscriptions || sent) return reply();
    sent = true;
    return reply(ends);
  };
  connect().mount({ notifications: [type] }, { onMessage: message => seen.push(message.data) });
  await until(() => actions('acknowledge').length === ends.length);
  assert.deepEqual(seen, ends.map(item => item.data));
  assert.deepEqual(actions('acknowledge').sort(), ends.map(item => item.lease).sort());
  assert.deepEqual(fake.lastStream.call.json.jobs, []);
});
