// Whatever a page does in a callback, the client never asks in a tight loop (see `Pace`).
import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import type { Client, Subscription, Topics } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, setup, until, wait } from './page.ts';

setup();

const job = '0190a000-0000-7000-8000-000000000001';
const later = '0190a000-0000-7000-8000-000000000002';
const scopes = [{ name: 'case', key: ada }];
const other = [{ name: 'case', key: bram }];
const window = 1500;

/** Everything that the client asked for by itself. */
const asked = () => ({
  token: fake.tokenRequests.length,
  events: fake.callsTo('events').length,
  reads: fake.calls.filter(call => call.method === 'GET' && call.path.includes('/jobs/')).length,
});

/** The most that one kind of request may be asked in the window, see `Pace`. */
const most = () => times.burst + Math.ceil(window / times.refill) + 1;

function assertCalm(before = { token: 0, events: 0, reads: 0 }, lines = { token: 1, events: 1, reads: 1 }): void {
  const after = asked();
  for (const kind of ['token', 'events', 'reads'] as const) {
    const count = after[kind] - before[kind];
    // A refused token is replaced and the same request is sent once more, in the same turn.
    const allowed = most() * lines[kind] + (kind === 'token' ? 0 : fake.refusedTokens);
    assert.ok(count <= allowed, `${count} ${kind} requests in ${window} ms, at most ${allowed}`);
  }
}

function longPause(t: TestContext): void {
  const random = crypto.getRandomValues.bind(crypto);
  t.mock.method(crypto, 'getRandomValues', (words: ArrayBufferView<ArrayBuffer>) =>
    words instanceof Uint32Array ? words.fill(4999) : random(words));
}

function followFromOnEnd(client: Client): () => void {
  let stopped = false;
  const follow = () => client.follow({ scopes }, { onEnd: () => void (stopped || follow()) });
  follow();
  return () => (stopped = true);
}

for (const [name, fail] of [
  ['a server that fails', () => (fake.onOpen = () => problem(500, 'failed'))],
  ['a server that refuses', () => (fake.onOpen = () => problem(400, 'invalid'))],
  [
    'a portal that gives no token',
    () => (fake.tokenAnswer = () => ({ headers: { 'Content-Type': 'application/json' }, json: { ErrorId: 'IDX' } })),
  ],
] as const) {
  test(`following again from onEnd waits longer each time: ${name}`, async t => {
    Object.assign(times, { reconnect: 5000, reconnectMost: 30_000, gather: 50 });
    longPause(t);
    fail();
    const stop = followFromOnEnd(connect());
    await wait(window);
    stop();
    assert.ok(asked().events <= 1 && asked().token <= 1, JSON.stringify(asked()));
  });
}

test('following again from onEnd after sign-out does not ask the portal over and over', async t => {
  Object.assign(times, { reconnect: 5000, reconnectMost: 30_000, gather: 50 });
  longPause(t);
  const client = connect();
  let ready = false;
  let signedOut = 0;
  client.addEventListener('signedout', () => signedOut++);
  client.follow({ scopes }, { onReady: () => (ready = true) });
  const stop = followFromOnEnd(client);
  await until(() => ready);
  fake.user = null;
  fake.expireTokens();
  const before = asked();
  await assert.rejects(client.run('case.list'), { code: 'sign_in' });
  await wait(window);
  stop();
  assert.ok(asked().token - before.token <= 2, `${asked().token - before.token} token requests`);
  assert.ok(signedOut <= 2, `${signedOut} signedout events`);
});

test('closing and following again from onReady stays within the allowance', async () => {
  times.refill = 100;
  const client = connect();
  let subscription: Subscription;
  let turns = 0;
  let stopped = false;
  const follow = (topics: Topics) => {
    subscription = client.follow(topics, {
      onReady: () => {
        if (!stopped) {
          subscription.close();
          follow({ scopes: ++turns % 2 ? other : scopes });
        }
      },
    });
  };
  follow({ scopes });
  await wait(window);
  stopped = true;
  assert.ok(turns >= times.burst, `${turns} turns: the first ones do not wait`);
  assertCalm();
});

test('following a job again from its own state stays within the allowance', async () => {
  times.refill = 100;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const client = connect();
  let subscription: Subscription;
  let stopped = false;
  const follow = () => {
    subscription = client.follow(
      { jobs: [job] },
      {
        onJob: () => {
          if (!stopped) {
            subscription.close();
            follow();
          }
        },
      },
    );
  };
  follow();
  await wait(window);
  stopped = true;
  assertCalm();
});

test('following again after a refused topic stays within the allowance', async () => {
  times.refill = 100;
  fake.onStream = stream => stream.send('ready', { refused: [0] }, '1');
  const client = connect();
  let stopped = false;
  const follow = () => client.follow({ scopes }, { onRefused: () => void (stopped || follow()) });
  follow();
  await wait(window);
  stopped = true;
  assertCalm();
});

/** A small random number generator, so that a failure can be run again. */
function seeded(seed: number): (count: number) => number {
  let state = seed;
  return count => {
    state = (Math.imul(state, 1_664_525) + 1_013_904_223) >>> 0;
    return (state >>> 16) % count;
  };
}

for (const seed of [1, 2, 3, 4, 5, 6, 7, 8]) {
  test(`random callbacks and server answers stay within the allowance, seed ${seed}`, async () => {
    times.refill = 100;
    const random = seeded(seed);
    fake.jobs.set(job, { id: job, state: 'running', version: 1 });
    fake.jobs.set(later, { id: later, state: 'succeeded', version: 1 });
    const answer = () => {
      const stream = fake.streams.at(-1);
      if (stream && !stream.closed) {
        [
          () => stream.send('changed', { scope: 'case', key: ada }, '2'),
          () => stream.send('reset', { reason: 'position' }),
          () => stream.send('job', { id: job, state: 'waiting', version: 2 }, '3'),
          () => stream.end('permission'),
          () => stream.end('time'),
          () => stream.drop(),
        ][random(6)]!();
      }
    };
    fake.onStream = stream => {
      stream.send('ready', { refused: random(4) === 0 ? [0] : [] }, '1');
      setTimeout(answer, random(5));
    };
    fake.onOpen = () =>
      (random(6) === 0 ? [problem(500, 'failed'), problem(400, 'invalid'), problem(503, 'unavailable')][random(3)] : undefined) as never;

    const client = connect();
    const subscriptions: Subscription[] = [];
    let stopped = false;
    let budget = 100_000;
    const act = () => {
      // Kept apart from the page's own turns, so that no run of callbacks can block the test.
      if (stopped || budget-- <= 0) {
        return;
      }
      switch (random(8)) {
        case 0:
        case 1:
        case 2: {
          const topics = [{ scopes }, { scopes: other }, { jobs: [job] }, { jobs: [later] }][random(4)]!;
          const subscription = client.follow(topics, {
            onReady: act,
            onReset: act,
            onJob: act,
            onChanged: act,
            onMode: act,
            onRefused: act,
            onEnd: act,
          });
          subscriptions.push(subscription);
          break;
        }
        case 3:
        case 4:
          subscriptions.splice(random(subscriptions.length || 1), 1)[0]?.close();
          break;
        case 5:
          if (random(4) === 0) {
            // The portal session ends, and the page runs something that finds out.
            fake.user = null;
            fake.expireTokens();
          } else {
            fake.user = ada;
          }
          void client.run('case.list').catch(() => undefined);
          break;
      }
    };
    client.addEventListener('signedout', act);
    // The user keeps doing things too.
    const user = setInterval(() => {
      act();
      answer();
    }, 7);
    await wait(window);
    stopped = true;
    clearInterval(user);
    // Two connections: the one before and after a sign-out share their line, and two jobs have their own.
    assertCalm(undefined, { token: 1, events: 1, reads: 2 });
  });
}
