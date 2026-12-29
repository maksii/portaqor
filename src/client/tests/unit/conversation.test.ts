import assert from 'node:assert/strict';
import { test } from 'node:test';
import { ada, bram, problem } from '../../testing/index.ts';
import { times } from '../../src/time.ts';
import { connect, fake, input, setup, show, until, wait } from './page.ts';

setup();

const scope = { name: 'order', key: ada };
const me = crypto.randomUUID(), other = crypto.randomUUID(), id = crypto.randomUUID();

test('a chosen conversation keeps its audience and retries a send with the same room and request', async () => {
  const view = connect().mount({ scopes: [scope] }, {});
  const viewers = [other];
  const room = view.conversation<{ text: string }>(viewers);
  viewers.length = 0;
  let exists = false;
  const actions: string[] = [];
  const requests: string[] = [];
  fake.onConversation = ({ json }) => {
    actions.push(json.action);
    assert.deepEqual(json.viewers, [other]);
    assert.deepEqual([json.scope, json.key], ['order', ada]);
    if (json.action === 'open') exists = true;
    if (json.action === 'send') {
      assert.equal(json.id, id);
      requests.push(json.request);
      if (requests.length === 1) return { status: 503, headers: { 'Retry-After': '0' }, json: { code: 'unavailable' } };
    }
    if (json.action === 'mark') assert.equal(json.through, 3);
    if (json.action === 'end') exists = false;
    return { json: {
      me, viewers: [me, other], private: [], id: exists ? id : null,
      entries: exists ? [{ sequence: 3, from: other, at: '2026-02-02T03:04:05.123Z', data: { text: 'reply' } }] : [],
      unread: exists && json.action !== 'mark' ? 1 : 0,
    } };
  };
  await room.send({ text: 'hello' });
  assert.equal(requests.length, 2);
  assert.ok(requests[0]);
  assert.equal(requests[0], requests[1]);
  assert.equal(room.entries[0]!.data.text, 'reply');
  assert.equal(room.entries[0]!.at, '2026-02-02T03:04:05.123Z');
  assert.equal(room.unread, 1);
  await room.markRead();
  assert.equal(room.unread, 0);
  await room.end();
  assert.deepEqual(room.entries, []);
  assert.deepEqual(actions, ['open', 'send', 'send', 'mark', 'end']);
  view.close();
  await assert.rejects(room.read());
});

test('subscriptions wait for ready, clear on close, and report only changes to this conversation', async () => {
  fake.onStream = () => undefined;
  let reads = 0, changes = 0;
  fake.onConversation = () => {
    reads++;
    return { json: { me, viewers: [me, other], private: [[me, other]], id,
      entries: [{ from: other, sequence: 5, data: { text: 'private' } }], unread: 1 } };
  };
  const view = connect().mount({ scopes: [scope] }, {});
  const chat = view.conversation('all', () => changes++);
  await until(() => fake.streams.length);
  assert.equal(reads, 0);
  fake.lastStream.send('ready', { refused: [] }, '1');
  await until(() => changes > 0);
  assert.deepEqual(chat.private, [[me, other]]);
  assert.equal(chat.unread, 1);
  await chat.read();
  assert.equal(changes, 1);
  view.close();
  assert.equal(chat.entries.length, 0);
  assert.equal(chat.unread, 0);
  assert.equal(chat.private.length, 0);
  assert.equal(chat.me, undefined);
});

test('ambiguous views and an empty private audience fail locally', () => {
  const view = connect().mount({ scopes: [scope, { ...scope, key: 'other' }] }, {});
  assert.throws(() => view.conversation('all'));
  const one = connect().mount({ scopes: [scope] }, {});
  assert.throws(() => one.conversation([]));
});

test('automatic reads stop on hidden and idle tabs, even while the stream stays open', async () => {
  times.poll = 15;
  let reads = 0;
  fake.onStream = stream => stream.send('ready', { refused: [], present: true }, '1');
  fake.onConversation = () => {
    reads++;
    return { json: { me, viewers: [me], private: [], id: null, entries: [], unread: 0 } };
  };
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all', () => {});
  await until(() => reads === 1);
  show('hidden');
  await wait(100);
  assert.equal(reads, 1);
  show('visible');
  await until(() => reads > 1);
  times.idle = 0;
  await wait(40);
  const inactive = reads;
  await wait(100);
  assert.equal(reads, inactive);
  times.idle = 60_000;
  input();
  await until(() => reads > inactive);
  chat.close();
});

test('end follows a queued send and also works on an unopened handle', async () => {
  const calls: string[] = [];
  const snapshot = { me, viewers: [me], private: [], entries: [], unread: 0 };
  fake.onConversation = ({ json }) => {
    calls.push(json.action);
    if (json.action === 'end') assert.equal(json.id, id);
    return { json: { ...snapshot, id: json.action === 'end' ? null : id } };
  };
  const view = connect().mount({ scopes: [scope] }, {});
  const chat = view.conversation('all');
  await Promise.all([chat.send({ text: 'one' }), chat.end()]);
  assert.deepEqual(calls, ['open', 'send', 'end']);
  await view.conversation('all').end();
  assert.deepEqual(calls.slice(3), ['read', 'end']);
});

test('a late read of the replacement cannot retarget an end of the original conversation', async () => {
  const replacement = crypto.randomUUID();
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  let first = true;
  let target: string | undefined;
  fake.onConversation = ({ json }) => {
    if (json.action === 'end') {
      target = json.id;
      return problem(409, 'conflict');
    }
    const room = first ? id : replacement;
    first = false;
    return { json: { me, viewers: [me], private: [], entries: [], unread: 0, id: room } };
  };
  await chat.read();
  await assert.rejects(Promise.all([chat.read(), chat.end()]), { code: 'conflict' });
  assert.equal(target, id);
});

for (const [user, code] of [[null, 'sign_in'], [bram, 'other_user']] as const) {
  test(`a conversation stops and forgets the earlier user's entries on ${code}`, async () => {
    const view = connect().mount({ scopes: [scope] }, { onEnd() {} });
    const room = view.conversation([other]);
    fake.onConversation = () => ({ json: { me, viewers: [me, other], private: [[me, other]], id,
      entries: [{ from: other, sequence: 5, data: { text: 'private' } }], unread: 1 } });
    await room.read();
    assert.equal(room.unread, 1);
    fake.user = user;
    fake.expireTokens();
    await assert.rejects(room.read(), { code });
    assert.ok(view.signal.aborted);
    assert.deepEqual(room.entries, []);
    assert.deepEqual(room.private, []);
    assert.equal(room.me, undefined);
    const calls = fake.calls.length;
    await assert.rejects(room.send({ text: 'after sign-out' }));
    assert.equal(fake.calls.length, calls);
  });
}

test('the conversation fake allows only a signed-in POST to reach its handler', async () => {
  const url = fake.apiUrl + '/v1/customers/conversation';
  const authorization = 'Bearer ' + await fake.tokenProvider({ clientId: 'portaqor' });
  let calls = 0;
  fake.onConversation = () => ({ json: { count: ++calls } });
  assert.equal((await fetch(url, { method: 'POST' })).status, 403);
  assert.equal((await fetch(url, { headers: { authorization } })).status, 403);
  assert.equal((await fetch(url, { method: 'POST', headers: { authorization } })).status, 200);
  assert.equal(calls, 1);
});

test('overlapping reads share a poll and an unchanged history still refreshes the viewers and private groups', async () => {
  const revision = crypto.randomUUID();
  const calls: unknown[] = [];
  fake.onConversation = ({ json }) => {
    calls.push(json);
    if (calls.length === 1) return { json: { me, id, revision, viewers: [me], private: [],
      entries: [{ from: other, sequence: 4, data: { text: 'still here' } }], unread: 1 } };
    return { json: { me, id, revision, viewers: [me, other], private: [[me, other]], unchanged: true } };
  };
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  await Promise.all(Array.from({ length: 10 }, () => chat.read()));
  assert.equal(calls.length, 1);
  const entries = chat.entries;
  await chat.read();
  assert.deepEqual(calls[1], { scope: scope.name, key: scope.key, action: 'read', revision, seenAs: me });
  assert.equal(chat.entries, entries);
  assert.equal(chat.unread, 1);
  assert.deepEqual(chat.viewers, [me, other]);
  assert.deepEqual(chat.private, [[me, other]]);
});

test('a write separates two reads and the second one uses its reply', async () => {
  const actions: string[] = [];
  const first = crypto.randomUUID(), second = crypto.randomUUID();
  let afterSend = false;
  fake.onConversation = ({ json }) => {
    actions.push(json.action);
    if (json.action === 'send') afterSend = true;
    if (afterSend && json.action === 'read') {
      assert.equal(json.revision, second);
      return { json: { id, me, revision: second, viewers: [me], private: [], unchanged: true } };
    }
    return { json: { id, me, revision: afterSend ? second : first, viewers: [me], private: [],
      entries: afterSend ? [{ from: me, sequence: 1, data: 'one' }] : [], unread: 0 } };
  };
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  await Promise.all([chat.read(), chat.send('one'), chat.read()]);
  assert.deepEqual(actions, ['read', 'send', 'read']);
  assert.equal(chat.entries[0]!.data, 'one');
});

test('a host without conditional reads receives one ordinary retry during a rolling upgrade', async () => {
  const snapshot = { me, id, viewers: [me], private: [], entries: [], unread: 0 };
  const revision = crypto.randomUUID();
  let requests = 0;
  fake.onConversation = ({ json }) => {
    if (++requests === 1) return { json: { ...snapshot, revision } };
    if (json.revision) return problem(400, 'invalid');
    return { json: snapshot };
  };
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  await chat.read();
  await chat.read();
  await chat.read();
  assert.equal(requests, 4);
});

test('a short reply can reuse only this viewer’s history in the same room', async () => {
  const revision = crypto.randomUUID();
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  for (const mismatch of [{ me: other }, { id: crypto.randomUUID() }, { revision: crypto.randomUUID() }]) {
    const snapshot = { me, id, revision, viewers: [me], private: [] };
    fake.onConversation = () => ({ json: { ...snapshot, entries: [{ from: me, data: 'old', sequence: 1 }], unread: 0 } });
    await chat.read();
    fake.onConversation = () => ({ json: { ...snapshot, ...mismatch, unchanged: true } });
    await assert.rejects(chat.read(), { code: 'failed' });
    assert.equal(chat.entries.length, 0);
  }
});

test('a change in just one private group wakes the callback, a malformed group cannot replace the last snapshot', async () => {
  let changes = 0;
  let groups: unknown = [[me, other]];
  const revision = crypto.randomUUID();
  fake.onConversation = ({ json }) => ({ json: {
    me, id, revision, viewers: [me, other], private: groups,
    ...(json.revision ? { unchanged: true } : { entries: [], unread: 0 }),
  } });
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all', () => changes++);
  await until(() => changes === 1);
  await chat.read();
  assert.equal(changes, 1);
  groups = [[me, crypto.randomUUID()]];
  await chat.read();
  assert.equal(changes, 2);
  const known = chat.private;
  groups = [null];
  await assert.rejects(chat.read(), { code: 'failed' });
  assert.equal(chat.private, known);
});

test('the page controls automatic conversation reads without losing manual updates', async () => {
  times.poll = 20;
  const view = connect().mount({ scopes: [scope] }, {});
  const reads: string[] = [];
  fake.onConversation = ({ json }) => {
    reads.push(json.action);
    return { json: { me, id, viewers: [me], private: [], entries: [], unread: 0 } };
  };
  let updates = 0;
  const chat = view.conversation('all', () => updates++, { pollInterval: 0 });
  await until(() => fake.streams.length);
  await wait(100);
  assert.deepEqual(reads, []);
  await chat.read();
  assert.equal(updates, 1);
  assert.deepEqual(reads, ['read']);
  assert.throws(() => view.conversation('all', undefined, { pollInterval: 0.01 }));
  assert.throws(() => view.conversation('all', undefined, { pollInterval: NaN }));
  const slow = view.conversation('all', () => {}, { pollInterval: 30 });
  await until(() => reads.length === 2);
  await wait(100);
  assert.equal(reads.length, 2);
  slow.close();
});

test('the first participant can join before anyone sends and the next send uses the same room', async () => {
  const calls: string[] = [];
  fake.onConversation = ({ json }) => {
    calls.push(json.action);
    if (json.action === 'send') assert.equal(json.id, id);
    return { json: { me, id, viewers: [me], private: [], entries: [], unread: 0 } };
  };
  const chat = connect().mount({ scopes: [scope] }, {}).conversation('all');
  await chat.join();
  await chat.send({ text: 'first' });
  assert.deepEqual(calls, ['open', 'send']);
});

test('one summary watches all badges independently of opened chats and shares concurrent reads', async () => {
  const view = connect().mount({ scopes: [scope] }, {});
  const groups = Array.from({ length: 4 }, () => ({ viewers: [me, crypto.randomUUID()], unread: 2 }));
  let reads = 0, changes = 0;
  fake.onConversation = ({ path, json }) => {
    assert.ok(path.endsWith('/conversation/unread'));
    assert.deepEqual(json, { scope: scope.name, key: scope.key });
    reads++;
    return { json: { all: 1, private: groups } };
  };
  const badges = view.unread(() => changes++, { pollInterval: 0 });
  await until(() => fake.streams.length);
  assert.equal(reads, 0);
  await Promise.all(Array.from({ length: 10 }, () => badges.read()));
  assert.equal(reads, 1);
  assert.equal(badges.all, 1);
  assert.deepEqual(badges.private, groups);
  await badges.read();
  assert.equal(changes, 1);
  groups[2]!.unread = 0;
  await badges.read();
  assert.equal(changes, 2);
  assert.equal(badges.private[2]!.unread, 0);
  view.close();
  assert.equal(badges.all, 0);
  assert.deepEqual(badges.private, []);
  await assert.rejects(badges.read());
});

test('one active summary stops while hidden and clears on refusal', async () => {
  times.poll = 15;
  let reads = 0;
  fake.onConversation = () => {
    reads++;
    return { json: { all: reads, private: [] } };
  };
  const errors: unknown[] = [];
  const view = connect().mount({ scopes: [scope] }, { onError: e => errors.push(e) });
  const badges = view.unread(() => {});
  await until(() => badges.all > 0);
  show('hidden');
  const before = reads;
  await wait(100);
  assert.equal(reads, before);
  fake.onConversation = () => problem(403, 'denied');
  show('visible');
  await until(() => errors.length > 0);
  assert.equal(badges.all, 0);
  assert.throws(() => view.unread(undefined, { pollInterval: 0.01 }));
  assert.throws(() => connect().mount({ scopes: [scope, { ...scope, key: 'other' }] }, {}).unread());
  view.close();
});

test('invalid counts and malformed private groups cannot replace a known summary', async () => {
  const view = connect().mount({ scopes: [scope] }, {});
  const badges = view.unread();
  fake.onConversation = () => ({ json: { all: 3, private: [] } });
  await badges.read();
  for (const json of [{ all: -1, private: [] }, { all: 0, private: [null] },
    { all: 1, private: [{ viewers: [null], unread: 1 }] }, { all: 2, private: [{ viewers: [me, other], unread: 0.5 }] }]) {
    fake.onConversation = () => ({ json });
    await assert.rejects(badges.read(), { code: 'failed' });
    assert.equal(badges.all, 3);
    assert.deepEqual(badges.private, []);
  }
  badges.close();
  assert.equal(badges.all, 0);
  await assert.rejects(badges.read());
  view.close();
});

test('live polling, a conversation and its unread summary all schedule pollInterval in seconds', async t => {
  const timers = t.mock.method(globalThis, 'setTimeout');
  fake.onConversation = ({ path }) => path.endsWith('/unread')
    ? { json: { all: 0, private: [] } }
    : { json: { me, id, viewers: [me], private: [], entries: [], unread: 0 } };
  const view = connect({ liveTransport: 'poll', pollInterval: 5 }).mount({ scopes: [scope] }, {});
  const intervals = () => timers.mock.calls.filter(call => call.arguments[1] === 5000).length;
  await until(() => intervals() >= 1);
  const live = intervals();
  view.conversation('all', () => {}, { pollInterval: 5 });
  await until(() => intervals() > live);
  const chat = intervals();
  view.unread(() => {}, { pollInterval: 5 });
  await until(() => intervals() > chat);
  view.unread(() => {}, { pollInterval: 1.5 });
  await until(() => timers.mock.calls.some(call => call.arguments[1] === 1500));
  for (const pollInterval of [-1, 0.9, 3601, 5000, Infinity, NaN]) {
    assert.throws(() => view.conversation('all', undefined, { pollInterval }));
    assert.throws(() => view.unread(undefined, { pollInterval }));
  }
  view.close();
});
