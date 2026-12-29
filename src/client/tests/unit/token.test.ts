import assert from 'node:assert/strict';
import { test } from 'node:test';
import { PortaqorError } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, bram, type Answer } from '../../testing/index.ts';
import { connect, fake, input, setup, show, signIn, until, wait } from './page.ts';

setup();

const code = (expected: string, more: object = {}) => (error: unknown) => {
  assert.ok(error instanceof PortaqorError);
  assert.equal(error.code, expected);
  for (const [name, value] of Object.entries(more)) {
    assert.equal(error[name as keyof PortaqorError], value);
  }
  return true;
};

function heard(client: EventTarget): string[] {
  const events: string[] = [];
  for (const name of ['signedout', 'otheruser', 'idle', 'active']) {
    client.addEventListener(name, () => events.push(name));
  }
  return events;
}

const ok = () => ({ json: {} });

test('all calls share one token request, and the token is used again', async () => {
  fake.operations['x'] = ok;
  fake.tokenDelay = 20;
  const client = connect();
  await Promise.all(Array.from({ length: 10 }, (_, a) => client.run('x', { a })));
  await client.run('x');
  assert.equal(fake.tokenRequests.length, 1);
  const [form] = fake.tokenRequests;
  assert.equal(form?.get('client_id'), 'portaqor');
  assert.equal(form?.get('response_type'), 'token');
  assert.match(form?.get('state') ?? '', /^[\w-]{20}$/);
  assert.match(form?.get('nonce') ?? '', /^[\w-]{20}$/);
});

test('one caller that gives up does not take the token from the others', async () => {
  fake.operations['x'] = ok;
  fake.tokenDelay = 40;
  const client = connect();
  const gone = assert.rejects(client.run('x', { a: 1 }, { signal: AbortSignal.timeout(5) }), { name: 'TimeoutError' });
  await client.run('x', { a: 2 });
  await gone;
  assert.equal(fake.tokenRequests.length, 1);
});

for (const skew of [-7200, 0, 7200]) {
  test(`a token is renewed before it ends when the server's clock differs by ${skew} s`, async () => {
    fake.operations['x'] = ok;
    // Renewed after one second. The other second is for a busy machine, on which this process can stand still for a while.
    fake.lifetime = 2;
    fake.skew = skew;
    const client = connect();
    const start = performance.now();
    while (fake.tokenRequests.length < 3) {
      await client.run('x');
      await wait(5);
    }
    assert.equal(fake.refusedTokens, 0);
    assert.ok(performance.now() - start > 1900, 'renewed too early');
  });
}

test('a change of the visitor clock in either direction is harmless', async t => {
  fake.operations['x'] = ok;
  const client = connect();
  await client.run('x');
  const real = Date.now;
  t.after(() => (Date.now = real));
  Date.now = () => real() - 86_400_000;
  await client.run('x');
  assert.equal(fake.tokenRequests.length, 1);
  // Looks like a day of sleep, so the user has to come back first.
  Date.now = () => real() + 86_400_000;
  input();
  await client.run('x');
  await client.run('x');
  assert.equal(fake.tokenRequests.length, 2);
});

test('a refused token is replaced once, with the same key', async () => {
  fake.operations['x'] = ok;
  const client = connect();
  await client.run('x');
  fake.expireTokens();
  await client.run('x', { a: 1 });
  assert.equal(fake.refusedTokens, 1);
  assert.equal(fake.tokenRequests.length, 2);
  const keys = fake.callsTo('operations/x').slice(1).map(call => call.headers['idempotency-key']);
  assert.equal(keys.length, 2);
  assert.equal(keys[0], keys[1]);

  // A key that Portaqor does not know: no endless circle.
  fake.lifetime = 1;
  const refused = connect();
  const { token } = fake;
  fake.token = (user, form) => token.call(fake, user, form).replace(/.$/, '0');
  fake.calls = [];
  await assert.rejects(refused.run('x'), code('sign_in', { status: 401 }));
  assert.equal(fake.calls.length, 2);
});

test('a signed-out visitor is recognized, and a later call asks again', async () => {
  fake.operations['x'] = ok;
  fake.user = null;
  const client = connect();
  const events = heard(client);
  await assert.rejects(client.run('x'), code('sign_in'));
  assert.deepEqual(events, ['signedout']);
  assert.equal(fake.calls.length, 0);
  assert.equal(fake.tokenRequests.length, 1, 'not repeated');
  fake.user = ada;
  await client.run('x');
});

test('signing out ends running calls and subscriptions', async () => {
  fake.operations['x'] = () => ({ hang: true });
  const client = connect();
  const events = heard(client);
  const ended: string[] = [];
  client.follow({ scopes: [{ name: 'case', key: ada }] }, { onEnd: error => ended.push(error.code) });
  const running = assert.rejects(client.run('x'), code('sign_in'));
  await until(() => fake.streams.length === 1 && fake.callsTo('operations/x').length === 1);

  fake.user = null;
  times.tokenOnReturn = 0;
  show('hidden');
  show('visible');
  await running;
  assert.deepEqual(events, ['signedout']);
  assert.deepEqual(ended, ['sign_in']);
  await until(() => fake.lastStream.closed);
});

test('another user ends the client for good', async () => {
  fake.operations['x'] = ok;
  const client = connect();
  const events = heard(client);
  const ended: string[] = [];
  await client.run('x');
  client.follow({ scopes: [{ name: 'case', key: ada }] }, { onEnd: error => ended.push(error.code) });
  await until(() => fake.streams.length === 1);
  fake.user = bram;
  fake.expireTokens();
  await assert.rejects(client.run('x'), code('other_user'));
  assert.deepEqual(events, ['otheruser']);
  assert.deepEqual(ended, ['other_user']);
  const calls = fake.calls.length;
  await assert.rejects(client.run('x'), code('other_user'));
  await wait(50);
  assert.equal(fake.calls.length, calls, 'nothing is sent as the other user');
});

test('a second tab with another user makes the first one check at once', async () => {
  fake.operations['x'] = ok;
  const first = connect();
  const events = heard(first);
  await first.run('x');
  await connect().run('x');
  await wait(50);
  assert.equal(fake.tokenRequests.length, 2, 'the same user in two tabs needs no check');
  fake.user = bram;
  await connect().run('x');
  await until(() => events.length > 0);
  assert.deepEqual(events, ['otheruser']);
});

test('answers of the portal that are not a token', async () => {
  const jwt = { 'Content-Type': 'application/jwt', expires_in: '900' };
  const refusal = { ErrorId: 'PortalSTS0001', CorrelationId: 'c-1' };
  const cases: [Answer | ((form: URLSearchParams) => Answer), string, object][] = [
    [{ status: 400, json: refusal }, 'configuration', { reference: 'c-1', message: 'The portal gives no token: PortalSTS0001' }],
    [{ status: 400, text: '{ broken' }, 'configuration', { reference: undefined }],
    [{ status: 405, headers: { 'Content-Type': 'text/html' } }, 'configuration', { status: 405 }],
    [{ status: 200, headers: { 'Content-Type': 'text/html' }, text: '<html>' }, 'configuration', {}],
    [form => ({ headers: jwt, text: fake.token(ada, form) }), 'configuration', {}],
    [form => ({ headers: { ...jwt, state: form.get('state') ?? '' }, text: 'a.b' }), 'configuration', {}],
    [form => ({ headers: { ...jwt, state: form.get('state') ?? '' }, text: fake.token(ada, new URLSearchParams({ client_id: 'portaqor', nonce: 'old' })) }), 'configuration', {}],
    [form => ({ headers: { ...jwt, state: form.get('state') ?? '' }, text: fake.token(ada, new URLSearchParams({ client_id: 'other', nonce: form.get('nonce') ?? '' })) }), 'configuration', {}],
    [form => ({ headers: { 'Content-Type': 'application/jwt', state: form.get('state') ?? '' }, text: fake.token(ada, form) }), 'configuration', {}],
  ];
  for (const [answer, expected, more] of cases) {
    fake.tokenRequests = [];
    fake.tokenAnswer = form => (typeof answer === 'function' ? answer(form) : answer);
    await assert.rejects(connect().run('x'), code(expected, more));
    assert.equal(fake.tokenRequests.length, 1, 'a wrong configuration is not repeated');
  }
  assert.equal(fake.calls.length, 0);
});

test('a portal that cannot answer for a moment is asked again', async () => {
  fake.operations['x'] = ok;
  fake.tokenAnswer = () => [{ drop: true }, { status: 503, headers: { 'Content-Type': 'text/html' } }][fake.tokenRequests.length - 1];
  await connect().run('x');
  assert.equal(fake.tokenRequests.length, 3);
});

test('without input nothing is renewed, and input continues', async () => {
  fake.operations['x'] = ok;
  fake.lifetime = 0.2;
  times.idle = 300;
  const client = connect();
  const events = heard(client);
  const modes: string[] = [];
  fake.onStream = stream => {
    stream.send('ready', { refused: [] }, '1');
    setTimeout(() => stream.end('time'), 100);
  };
  client.follow({ scopes: [{ name: 'case', key: ada }] }, { onMode: mode => modes.push(mode) });
  await until(() => events.includes('idle'));
  const requests = fake.tokenRequests.length;
  await wait(200);
  assert.equal(fake.tokenRequests.length, requests);
  await assert.rejects(client.run('x'), code('idle'));
  assert.equal(modes.at(-1), 'paused');
  assert.equal(events.join(), 'idle');

  input();
  await until(() => modes.at(-1) === 'live');
  assert.deepEqual(events.slice(0, 2), ['idle', 'active']);
  await client.run('x');
});

test('a running job counts as input until it has ended', async () => {
  fake.lifetime = 0.2;
  times.idle = 200;
  fake.jobs.set(ada, { id: ada, type: 'case.import', state: 'running', version: 1 });
  const client = connect();
  const events = heard(client);
  fake.onStream = stream => {
    stream.send('ready', { refused: [] }, '1');
    setTimeout(() => stream.end('time'), 80);
  };
  client.follow({ jobs: [ada] }, {});
  await wait(700);
  assert.equal(events.length, 0);
  fake.jobs.set(ada, { id: ada, type: 'case.import', state: 'succeeded', version: 2 });
  fake.lastStream.send('job', { id: ada, state: 'succeeded', version: 2 }, '2');
  fake.onStream = stream => {
    stream.send('ready', { refused: [] }, '2');
    stream.send('job', { id: ada, state: 'succeeded', version: 2 }, '2');
    setTimeout(() => stream.end('time'), 80);
  };
  await until(() => events.includes('idle'));
});

test('an answer of the portal after close changes nothing', async () => {
  for (const user of [ada, null]) {
    fake.user = user;
    fake.tokenDelay = 30;
    const client = connect();
    const events = heard(client);
    const running = assert.rejects(client.run('x'), code('closed'));
    await wait(10);
    client.close();
    await running;
    await wait(60);
    assert.equal(events.length, 0);
  }
  assert.equal(fake.calls.length, 0);
});

test('the token stays inside the client', async () => {
  fake.operations['x'] = ok;
  const client = connect();
  await client.run('x');
  assert.deepEqual(Object.getOwnPropertyNames(client), []);
  assert.equal(JSON.stringify(client), '{}');
});

for (const status of [408, 429]) {
  test(`a portal that answers ${status} is asked again, and is no wrong configuration`, async () => {
    fake.operations['x'] = ok;
    fake.tokenAnswer = () => (fake.tokenRequests.length === 1 ? { status, json: {} } : undefined);
    await connect().run('x');
    assert.equal(fake.tokenRequests.length, 2);
  });
}

test('closing the client cancels a queued portal request', async () => {
  const client = connect();
  const running = assert.rejects(client.run('x'), code('closed'));
  client.close();
  await running;
  await wait(50);
  assert.equal(fake.tokenRequests.length, 0);
});

test('the portal can ask callers to wait longer than a call retries', async () => {
  fake.tokenAnswer = () => ({ status: 429, headers: { 'Retry-After': '60' } });
  await assert.rejects(connect().run('x'), code('network', { retryAfter: 60 }));
  assert.equal(fake.tokenRequests.length, 1);
});

test('a JSON 503 from the portal keeps the subscription and respects Retry-After', async () => {
  const attempts: number[] = [];
  fake.tokenAnswer = () => {
    attempts.push(performance.now());
    if (attempts.length === 1) return { status: 503, headers: { 'Retry-After': '1' }, json: { title: 'Busy' } };
    return undefined;
  };
  const events: string[] = [];
  connect().follow({ messages: true }, {
    onReady: () => events.push('ready'),
    onEnd: error => events.push(error.code),
  });
  await until(() => events.length > 0);
  assert.deepEqual(events, ['ready']);
  assert.equal(attempts.length, 2);
  assert.ok(attempts[1]! - attempts[0]! >= 990);
});

test('an explicit token refusal still gives the portal reference on a server error', async () => {
  fake.tokenAnswer = () => ({
    status: 503,
    headers: { 'Retry-After': '0' },
    json: { ErrorId: 'PortalSTS0001', CorrelationId: 'c-1' },
  });
  await assert.rejects(connect().run('x'), code('configuration', { reference: 'c-1', message: 'The portal gives no token: PortalSTS0001' }));
  assert.equal(fake.tokenRequests.length, 1);
});

for (const [user, error, event] of [[null, 'sign_in', 'signedout'], [bram, 'other_user', 'otheruser']] as const) {
  test(`closing the client in onEnd still delivers ${event}`, async () => {
    const client = connect();
    const events = heard(client);
    client.follow({ messages: true }, { onEnd: () => client.close() });
    await until(() => fake.streams.length === 1);
    fake.user = user;
    fake.expireTokens();
    await assert.rejects(client.run('x'), code(error));
    assert.deepEqual(events, [event]);
    await until(() => fake.lastStream.closed);
  });
}

test('a host token provider is shared and renewed once after a 401 without consulting the local portal', async () => {
  const calls: boolean[] = [];
  const client = connect({
    tokenProvider: async ({ clientId, signal, forceRefresh }) => {
      assert.equal(clientId, 'portaqor');
      assert.equal(signal.aborted, false);
      calls.push(forceRefresh);
      await wait(10);
      return fake.token('user', new URLSearchParams({ client_id: clientId }));
    },
  });
  fake.operations['x'] = ok;
  await Promise.all([client.run('x'), client.run('x')]);
  fake.expireTokens();
  await Promise.all([client.run('x'), client.run('x')]);
  assert.deepEqual(calls, [false, true]);
  assert.equal(fake.tokenRequests.length, 0);
});

test('a provider requires a client ID, a usable token for that audience and an expiry', async () => {
  assert.throws(() => connect({ clientId: undefined, tokenProvider: async () => null }), code('invalid'));
  const client = connect({ tokenProvider: async () => fake.token('user', new URLSearchParams({ client_id: 'another' })) });
  await assert.rejects(client.run('x'), code('configuration'));
  fake.skew = -2000;
  const expired = connect({ tokenProvider: async () => fake.token('user', new URLSearchParams({ client_id: 'portaqor' })) });
  await assert.rejects(expired.run('x'), code('configuration'));
  assert.equal(fake.calls.length, 0);
});

test('a host can report a lost session or a changed user during provider renewal', async () => {
  for (const user of [null, bram]) {
    let count = 0;
    const client = connect({
      tokenProvider: async ({ clientId }) => {
        const subject = count++ ? user : 'old';
        return subject && fake.token(subject, new URLSearchParams({ client_id: clientId }));
      },
    });
    fake.operations['x'] = ok;
    const events = heard(client);
    await client.run('x');
    fake.expireTokens();
    await assert.rejects(client.run('x'), code(user ? 'other_user' : 'sign_in'));
    assert.deepEqual(events, [user ? 'otheruser' : 'signedout']);
    client.close();
  }
});

test('explicit session end aborts a pending provider and never accepts a late token', async () => {
  let finish = () => {};
  let providerSignal: AbortSignal | undefined;
  const client = connect({
    tokenProvider: ({ clientId, signal }) => new Promise<string>(resolve => {
      providerSignal = signal;
      finish = () => resolve(fake.token('user', new URLSearchParams({ client_id: clientId })));
    }),
  });
  const events = heard(client);
  const pending = assert.rejects(client.run('x'), code('sign_in'));
  await until(() => providerSignal || fake.tokenRequests.length);
  client.endSession();
  finish();
  await pending;
  assert.ok(providerSignal?.aborted);
  await assert.rejects(client.run('x'), code('sign_in'));
  assert.deepEqual(events, ['signedout']);
  assert.equal(fake.calls.length, 0);
});

test('provider failures retry safely without exposing provider exception text', async () => {
  fake.operations['x'] = ok;
  let attempt = 0;
  const client = connect({ tokenProvider: async ({ clientId }) => {
    if (!attempt++) throw new Error('host details');
    return fake.token('user', new URLSearchParams({ client_id: clientId }));
  } });
  await client.run('x');
  assert.equal(attempt, 2);
  const busy = connect({ tokenProvider: async () => { throw new PortaqorError('limited', 'host details', { retryAfter: 65 }); } });
  await assert.rejects(busy.run('x'), code('limited', { retryAfter: 65, message: 'limited' }));
});

test('a late host result cannot replace the session after a token request timeout', async () => {
  times.tokenRequest = 50;
  fake.operations['x'] = ok;
  let attempt = 0, release = () => {};
  const client = connect({ tokenProvider: async ({ clientId }) => {
    const form = new URLSearchParams({ client_id: clientId });
    if (++attempt === 1) return new Promise<string>(resolve => { release = () => resolve(fake.token('old', form)); });
    return fake.token('current', form);
  } });
  const events = heard(client);
  await client.run('x');
  release();
  await client.run('x');
  assert.equal(attempt, 2);
  assert.deepEqual(events, []);
  const calls = fake.callsTo('operations/x');
  assert.equal(calls.length, 2);
  assert.ok(calls[0]?.headers['authorization'] === calls[1]?.headers['authorization']);
});

test('endSession in a signed-out handler closes the client without issuing another event', async () => {
  const client = connect({ tokenProvider: async () => null });
  const events = heard(client);
  client.addEventListener('signedout', () => client.endSession());
  await assert.rejects(client.run('x'), code('sign_in'));
  await assert.rejects(client.run('x'), code('sign_in'));
  assert.deepEqual(events, ['signedout']);
});

test('the portal cannot grant a token an unbounded lifetime or an empty subject', async () => {
  for (const [user, lifetime] of [[ada, 'Infinity'], [' ', '900']] as const) {
    fake.tokenAnswer = form => ({
      headers: { 'Content-Type': 'application/jwt', state: form.get('state')!, expires_in: lifetime },
      text: fake.token(user, form),
    });
    await assert.rejects(connect().run('x'), code('configuration'));
  }
  assert.equal(fake.calls.length, 0);
});

test('a token that ran out while the browser slept cannot be used after restoration', async t => {
  const clock = Date.now;
  t.after(() => { Date.now = clock; });
  fake.tokenAnswer = form => {
    const text = fake.token(ada, form);
    Date.now = () => clock() + 2 * 86_400_000;
    return { headers: { 'Content-Type': 'application/jwt', state: form.get('state')!, expires_in: '900' }, text };
  };
  await assert.rejects(signIn(connect()), code('network'));
});
