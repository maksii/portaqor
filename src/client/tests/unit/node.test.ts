// The client without a page: no stand-ins for the browser here, so this file must not import `page.ts`.
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { after, before, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { createClient, type ClientOptions } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, fakePortaqor, type FakePortaqor } from '../../testing/index.ts';

let fake: FakePortaqor;
before(async () => { fake = await fakePortaqor(); });
after(() => fake.stop());

const connect = (options: Partial<ClientOptions> = {}) => createClient({
  url: fake.apiUrl, site: 'customers', clientId: 'portaqor',
  tokenProvider: fake.tokenProvider, ...options,
});

test('a program without a page runs operations and jobs and follows changes', async () => {
  assert.equal('document' in globalThis, false);
  fake.operations['x'] = () => ({ json: 1 });
  const client = connect();
  assert.equal(await client.run('x'), 1);

  const job = await client.startJob('case.report');
  Object.assign(fake.jobs.get(job.id)!, { state: 'succeeded', result: { pages: 3 } });
  assert.deepEqual((await job.finished()).result, { pages: 3 });

  const changes: string[] = [];
  const subscription = client.follow({ scopes: [{ name: 'case', key: ada }] }, {
    onReady: () => fake.lastStream.send('changed', { scope: 'case', key: ada }),
    onChanged: ({ key }) => { changes.push(key!); },
  });
  await new Promise<void>((resolve, reject) => {
    const limit = setTimeout(() => reject(new Error('No change arrived.')), 3000);
    const poll = setInterval(() => {
      if (!changes.length) return;
      clearInterval(poll);
      clearTimeout(limit);
      resolve();
    }, 2);
  });
  assert.deepEqual(changes, [ada]);
  subscription.close();
  client.close();
});

test('nobody can be idle without a page', async t => {
  const idle = times.idle;
  t.after(() => { times.idle = idle; });
  times.idle = 0;
  fake.operations['x'] = () => ({ json: 1 });
  const client = connect();
  assert.equal(await client.run('x'), 1);
  client.close();
});

test('a closed client lets the program end by itself', async () => {
  fake.operations['x'] = () => ({ json: 1 });
  const index = fileURLToPath(new URL('../../src/index.ts', import.meta.url));
  const token = fake.token(ada, new URLSearchParams({ client_id: 'portaqor' }));
  const { stdout } = await promisify(execFile)(process.execPath, ['--input-type=module', '--eval', `
    const { createClient } = await import(${JSON.stringify(index)});
    const client = createClient({ url: ${JSON.stringify(fake.apiUrl)}, site: 'customers', clientId: 'portaqor', tokenProvider: async () => ${JSON.stringify(token)} });
    console.log(await client.run('x'));
    client.close();
  `], { timeout: 10_000 });
  assert.equal(stdout.trim(), '1');
});

test('a Node worker without navigator can follow active-tab notifications', async () => {
  const descriptor = Object.getOwnPropertyDescriptor(globalThis, 'navigator');
  Reflect.deleteProperty(globalThis, 'navigator');
  const client = connect();
  const notice = { type: 'job.ended', data: { state: 'failed' }, deliveryId: crypto.randomUUID(), lease: crypto.randomUUID() };
  let sent = false;
  fake.onNotifications = () => {
    const notifications = sent ? [] : [notice];
    sent = true;
    return { json: { notifications, leaseSeconds: 30 } };
  };
  try {
    const end = await new Promise<unknown>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('No message arrived.')), 3000);
      client.follow({ notifications: [notice.type] }, {
        onMessage: message => { clearTimeout(timer); resolve(message.data); },
        onEnd: error => { clearTimeout(timer); reject(error); },
      });
    });
    assert.deepEqual(end, notice.data);
  } finally {
    client.close();
    if (descriptor) Object.defineProperty(globalThis, 'navigator', descriptor);
  }
});

test('a Node worker can choose polling and manual call retries independently of page activity', async () => {
  const client = connect({ retry: false, liveTransport: 'poll', hiddenAfter: 0, idleAfter: 0.001 });
  let calls = 0;
  fake.operations['manual'] = () => ++calls === 1 ? { drop: true } : { json: 42 };
  try {
    await assert.rejects(client.run('manual'), { code: 'network', outcome: 'unknown' });
    assert.equal(await client.run('manual'), 42);
    const mode = await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('No live mode.')), 3000);
      client.follow({ scopes: [{ name: 'case', key: ada }] }, {
        onMode(mode) { clearTimeout(timer); resolve(mode); },
        onEnd(error) { clearTimeout(timer); reject(error); },
      });
    });
    assert.equal(mode, 'polling');
  } finally {
    client.close();
  }
});
