import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { TabStorage } from '../../src/index.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, setup, until, wait } from './page.ts';

setup();

interface Draft { text: string; key: string }
const draft: Draft = { text: 'An unsent comment', key: 'k-1' };

/** Tab storage as a browser has it. */
function tab() {
  const data = new Map<string, string>();
  const storage: TabStorage = {
    getItem: key => data.get(key) ?? null,
    setItem: (key, value) => { data.set(key, value); },
    removeItem: key => { data.delete(key); },
  };
  return { data, storage: () => storage };
}

test('a value survives a reload of the same user and names nobody', async () => {
  const { data, storage } = tab();
  const first = connect({ jobStorage: storage });
  await first.tabStore<Draft>('comment').set(draft);
  await first.tabStore('filter').set({ open: true });
  const text = JSON.stringify([...data]);
  assert.ok(!text.includes(ada));
  for (const { headers } of fake.calls) assert.ok(!text.includes(headers['authorization']?.slice(7) ?? '-'));
  assert.ok(!text.includes(fake.token(ada, new URLSearchParams({ client_id: 'portaqor' })).split('.')[1]!));
  first.close();

  const second = connect();
  const comment = second.tabStore<Draft>('comment', storage);
  assert.deepEqual(await comment.get(), draft);
  // Each read gives a copy of its own.
  assert.notEqual(await comment.get(), await comment.get());
  await comment.remove();
  assert.equal(await comment.get(), undefined);
  assert.deepEqual(await second.tabStore('filter', storage).get(), { open: true });
  await second.tabStore('filter', storage).remove();
  assert.equal(data.size, 0);
});

test('the next user of a tab neither gets nor keeps what the previous one stored, under any name', async () => {
  const { data, storage } = tab();
  const first = connect({ jobStorage: storage });
  await first.tabStore('comment').set(draft);
  // The page leaves for the portal's sign-out, so this client never hears of it.
  first.close();
  assert.equal(data.size, 1);
  fake.user = bram;
  assert.equal(await connect({ jobStorage: storage }).tabStore('another').get(), undefined);
  assert.equal(data.size, 0);
  fake.user = ada;
  assert.equal(await connect({ jobStorage: storage }).tabStore('comment').get(), undefined);
});

test('a sign-out and another user remove the stored values at once', async () => {
  for (const next of [null, bram]) {
    fake.user = ada;
    const { data, storage } = tab();
    const client = connect();
    await client.tabStore('comment', storage).set(draft);
    fake.user = next;
    let gone = false;
    client.addEventListener(next ? 'otheruser' : 'signedout', () => { gone = data.size === 0; });
    fake.onOpen = () => problem(401, 'sign_in') as never;
    client.follow({ scopes: [{ name: 'case', key: ada }] }, {});
    await until(() => gone);
    await assert.rejects(client.tabStore('comment', storage).set(draft), { code: next ? 'other_user' : 'sign_in' });
    assert.equal(data.size, 0);
  }
});

test('a write that is under way when the session ends stores nothing', async () => {
  const { data, storage } = tab();
  const client = connect();
  await client.tabStore('comment', storage).get();
  const writing = client.tabStore('comment', storage).set(draft);
  client.endSession();
  await assert.rejects(writing, { code: 'sign_in' });
  await wait(10);
  assert.equal(data.size, 0);
});

test('a late sign-out of an old client leaves the values of the next user', async () => {
  const { storage } = tab();
  const old = connect({ jobStorage: storage });
  await old.tabStore('comment').set(draft);
  fake.user = bram;
  const next = connect({ jobStorage: storage });
  await next.tabStore('comment').set('from the next user');
  old.endSession();
  assert.equal(await next.tabStore('comment').get(), 'from the next user');
});

test('sites, portal clients and session scopes have stores of their own', async () => {
  const { storage } = tab();
  const client = connect({ jobStorage: storage });
  await client.tabStore('comment').set(draft);
  for (const other of [{ site: 'partners' }, { sessionScope: 'other' }]) {
    assert.equal(await connect({ jobStorage: storage, ...other }).tabStore('comment').get(), undefined);
  }
  assert.deepEqual(await client.tabStore('comment').get(), draft);
});

test('blocked, full and damaged storage', async () => {
  const { data, storage } = tab();
  const client = connect();
  const full = () => ({ ...storage(), setItem: () => { throw new Error('QuotaExceededError'); } });
  await assert.rejects(client.tabStore('comment', full).set(draft), { code: 'unavailable' });
  await assert.rejects(client.tabStore('comment', () => { throw new Error('SecurityError'); }).get(), { code: 'unavailable' });
  const comment = client.tabStore('comment', storage);
  await comment.set(draft);
  for (const damaged of ['{', 'null', '{"owner":1}', '[]']) {
    data.set([...data.keys()][0]!, damaged);
    assert.equal(await comment.get(), undefined);
    await comment.set(draft);
    assert.deepEqual(await comment.get(), draft);
  }
});

test('a store needs a name, storage and a signed-in client', () => {
  const { storage } = tab();
  assert.throws(() => connect().tabStore('comment'), { code: 'invalid' });
  assert.throws(() => connect({ clientId: undefined, jobStorage: storage }).tabStore('comment'), { code: 'invalid' });
  assert.throws(() => connect({ jobStorage: storage }).tabStore(undefined as never), { code: 'invalid' });
});

test('a value can be changed without waiting once the user is known, and never for the next user', async () => {
  const { data, storage } = tab();
  const client = connect();
  const count = client.tabStore<number>('count', storage);
  assert.equal(count.update(() => 1), false);
  assert.equal(data.size, 0);
  assert.equal(await count.get(), undefined);
  assert.equal(count.update((value = 0) => value + 1), true);
  assert.equal(count.update((value = 0) => value + 1), true);
  assert.equal(await count.get(), 2);
  assert.equal(count.update(() => undefined), true);
  assert.equal(data.size, 0);
  count.update(() => 5);
  client.endSession();
  assert.equal(data.size, 0);
  assert.equal(count.update(() => 6), false);
  assert.equal(data.size, 0);
});

test('an in-place change to a draft is stored, including nested fields', async () => {
  const { storage } = tab();
  const form = connect({ jobStorage: storage }).tabStore<{ values: string[] }>('form');
  await form.set({ values: ['a'] });
  assert.equal(form.update(value => {
    value!.values.push('b');
    return value;
  }), true);
  assert.deepEqual(await form.get(), { values: ['a', 'b'] });
});

test('signing out from an update cannot restore the cleared draft', async () => {
  const { storage, data } = tab();
  const client = connect({ jobStorage: storage });
  const draft = client.tabStore('form');
  await draft.set('old');
  assert.equal(draft.update(() => {
    client.endSession();
    return 'new';
  }), false);
  assert.equal(data.size, 0);
});
