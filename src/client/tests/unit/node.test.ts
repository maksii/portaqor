// The client without a page: no stand-ins for the browser here, so this file must not import `page.ts`.
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { after, before, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { createClient, type ClientOptions } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, Fake } from '../fake-server.ts';

const fake = new Fake();
before(() => fake.start());
after(() => fake.stop());

const connect = (options: Partial<ClientOptions> = {}) => createClient({
  url: fake.apiUrl, site: 'customers', clientId: 'portaqor',
  tokenProvider: async ({ clientId }) => fake.token(ada, new URLSearchParams({ client_id: clientId })), ...options,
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
