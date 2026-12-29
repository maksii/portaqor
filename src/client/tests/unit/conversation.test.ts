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
      entries: exists ? [{ sequence: 3, from: other, data: { text: 'reply' } }] : [],
      unread: exists && json.action !== 'mark' ? 1 : 0,
    } };
  };
  await room.send({ text: 'hello' });
  assert.equal(requests.length, 2);
  assert.ok(requests[0]);
  assert.equal(requests[0], requests[1]);
  assert.equal(room.entries[0]!.data.text, 'reply');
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
