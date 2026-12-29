import assert from 'node:assert/strict';
import { test } from 'node:test';
import { PortaqorError, type ClientOptions } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, bram } from '../../testing/index.ts';
import { connect, fake, setup, show, signIn, until, wait } from './page.ts';

setup();

function token(subject: string, clientId = 'portaqor'): string {
  return fake.token(subject, new URLSearchParams({ client_id: clientId }));
}

test('apps sharing an origin only recheck sessions in the same context', async () => {
  let checks = 0;
  const client = connect({ tokenProvider: async () => { checks++; return token(ada); } });
  await signIn(client);
  for (const options of [
    { url: fake.apiUrl + '/other' }, { site: 'partners' }, { clientId: 'other' }, { sessionScope: 'other' },
  ] satisfies Partial<ClientOptions>[]) {
    await signIn(connect({ ...options, tokenProvider: async ({ clientId }) => token(bram, clientId) }));
  }
  fake.user = bram;
  await signIn(connect());
  await wait(50);
  assert.equal(checks, 1);
  assert.equal(fake.tokenRequests.length, 1);
});

test('legacy hints prompt a portal check but a new session never broadcasts across apps', async t => {
  const legacy = new BroadcastChannel('portaqor');
  t.after(() => legacy.close());
  const messages: unknown[] = [];
  legacy.onmessage = event => messages.push(event.data);
  const client = connect();
  let changed = false;
  client.addEventListener('otheruser', () => { changed = true; });
  await signIn(client);
  legacy.postMessage(null);
  legacy.postMessage({ user: 12 });
  legacy.postMessage({ user: ada });
  await wait(30);
  assert.equal(fake.tokenRequests.length, 1);
  fake.user = bram;
  legacy.postMessage({ user: bram });
  await until(() => changed);
  assert.deepEqual(messages, []);
});

test('blocked browser channels cannot prevent sign-in or closing the session', async t => {
  const original = globalThis.BroadcastChannel;
  t.after(() => { globalThis.BroadcastChannel = original; });
  globalThis.BroadcastChannel = class extends original {
    constructor(name: string) { super(name); this.close(); throw new Error('blocked'); }
  };
  const client = connect();
  await signIn(client);
  client.endSession();
  await assert.rejects(signIn(client), { code: 'sign_in' });
});

test('one tab signing out prompts one check per sibling without confirmation loops', async () => {
  const tabs = Array.from({ length: 5 }, () => connect());
  await Promise.all(tabs.map(tab => signIn(tab)));
  const lost: number[] = [];
  tabs.forEach((tab, i) => tab.addEventListener('signedout', () => lost.push(i)));
  fake.user = null;
  tabs[0]!.endSession();
  await until(() => lost.length === tabs.length);
  await wait(50);
  assert.equal(fake.tokenRequests.length, 2 * tabs.length - 1);
  assert.equal(new Set(lost).size, tabs.length);
});

test('an account switch supersedes a pending host refresh for every waiter', async () => {
  let release = () => {};
  let old: AbortSignal | undefined;
  const attempts: boolean[] = [];
  const client = connect({ tokenProvider: async ({ signal, forceRefresh }) => {
    attempts.push(forceRefresh);
    if (attempts.length === 1) return token(ada);
    if (attempts.length === 2) {
      old = signal;
      return new Promise<string>(resolve => { release = () => resolve(token(ada)); });
    }
    return token(bram);
  } });
  await signIn(client);
  times.tokenOnReturn = 0;
  show('hidden');
  show('visible');
  await until(() => old);
  const waiting = [client.run('one'), client.run('two')].map(call => assert.rejects(call, { code: 'other_user' }));
  const second = connect({ tokenProvider: async () => token(bram) });
  await signIn(second);
  await until(() => old?.aborted);
  release();
  await Promise.all(waiting);
  assert.ok(old?.aborted);
  assert.deepEqual(attempts, [false, true, true]);
  assert.equal(fake.calls.length, 0);
});

test('a failed account check never leaves an older token available to a new call', async () => {
  let attempts = 0;
  const client = connect({ tokenProvider: async () => {
    if (++attempts === 1) return token(ada);
    if (attempts === 2) throw new PortaqorError('unavailable');
    return token(bram);
  } });
  await signIn(client);
  times.tokenOnReturn = 0;
  show('hidden');
  show('visible');
  await until(() => attempts === 2);
  await assert.rejects(client.run('one'), { code: 'other_user' });
  assert.equal(fake.calls.length, 0);
});

test('a provider request pending across sleep is replaced with a forced refresh, even on first use', async t => {
  const clock = Date.now;
  t.after(() => { Date.now = clock; });
  let first: AbortSignal | undefined;
  const attempts: boolean[] = [];
  const client = connect({ tokenProvider: async ({ signal, forceRefresh }) => {
    attempts.push(forceRefresh);
    if (!first) {
      first = signal;
      return new Promise<string>(() => {});
    }
    return token(ada);
  } });
  const result = signIn(client);
  await until(() => first);
  show('hidden');
  Date.now = () => clock() + 2 * 86_400_000;
  show('visible');
  await result;
  assert.ok(first?.aborted);
  assert.deepEqual(attempts, [false, true]);
});

test('a session ending during saved job recovery cancels it with the session error', async () => {
  let started = false;
  const saved = new Map<string, string>();
  const storage = { getItem: (key: string) => saved.get(key) ?? null, setItem: (key: string, value: string) => { saved.set(key, value); }, removeItem: (key: string) => { saved.delete(key); } };
  await connect({ jobStorage: () => storage, tokenProvider: async () => token(ada) }).startJob('report', {}, { remember: 'report' });
  const client = connect({ jobStorage: () => storage, tokenProvider: async () => {
    started = true;
    return new Promise<string>(() => {});
  } });
  const loading = assert.rejects(client.resumeJob('report'), { code: 'sign_in' });
  await until(() => started);
  client.endSession();
  await loading;
});

test('blank or malformed session identifiers cannot overlap the visitor namespace', () => {
  for (const invalid of ['', ' ', null, 123]) {
    assert.throws(() => connect({ clientId: invalid as string }), { code: 'invalid' });
    assert.throws(() => connect({ sessionScope: invalid as string }), { code: 'invalid' });
  }
});

test('a different account reported during initial sign-in cannot take over a pending operation', async () => {
  let finish = () => {};
  const attempts: boolean[] = [];
  const first = connect({ tokenProvider: async ({ forceRefresh }) => {
    attempts.push(forceRefresh);
    if (forceRefresh) return token(bram);
    return new Promise<string>(resolve => { finish = () => resolve(token(ada)); });
  } });
  const pending = assert.rejects(first.run('update'), { code: 'other_user' });
  await until(() => attempts.length);
  const next = connect({ tokenProvider: async () => token(bram) });
  await signIn(next);
  await wait(40);
  finish();
  await pending;
  assert.deepEqual(attempts, [false, true]);
  assert.equal(fake.calls.length, 0);
});

test('a hint never signs out a different browser session if its own provider still confirms the account', async () => {
  let checks = 0;
  const first = connect({ tokenProvider: async () => { checks++; return token(ada); } });
  await signIn(first);
  await signIn(connect({ tokenProvider: async () => token(bram) }));
  await until(() => checks === 2);
  fake.operations['one'] = () => ({ json: 1 });
  assert.equal(await first.run('one'), 1);
  assert.equal(checks, 2);
});

test('a session hint pauses private reads through a temporary provider outage and restores them once confirmed', async () => {
  let checks = 0, release = () => {}, reads = 0;
  let stale: AbortSignal | undefined;
  const client = connect({ tokenProvider: async () => {
    if (++checks === 2) {
      await new Promise<void>(resolve => { release = resolve; });
      throw new PortaqorError('network');
    }
    return token(ada);
  } });
  const modes: string[] = [], shown: number[] = [];
  client.mount({ messages: true }, {
    read: async signal => {
      if (++reads === 1) {
        stale = signal;
        return new Promise<number>(() => {});
      }
      return reads;
    },
    onData: n => shown.push(n),
    onMode: mode => modes.push(mode),
  });
  await until(() => stale);
  const original = fake.lastStream;
  await signIn(connect({ tokenProvider: async () => token(bram) }));
  await until(() => checks === 2);
  assert.ok(stale?.aborted);
  await until(() => original.closed);
  assert.deepEqual(modes, ['live', 'paused']);
  assert.equal(fake.streams.length, 1);
  release();
  await until(() => shown.length);
  assert.equal(checks, 3);
  assert.equal(fake.streams.length, 2);
  assert.deepEqual(shown, [2]);
  assert.equal(modes.at(-1), 'live');
});
