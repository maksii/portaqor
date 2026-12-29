import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createClient, isFinal } from '../../src/core.ts';
import { ada, bram } from '../../testing/index.ts';
import { fake, setup, until } from './page.ts';

setup();

test('the core client runs operations, controls jobs and follows presence without optional features', async t => {
  const client = createClient({ url: fake.apiUrl, site: 'customers', clientId: 'portaqor' });
  t.after(() => client.close());
  for (const name of ['mount', 'queue', 'tabStore', 'rememberedJobs', 'resumeJob', 'forgetJob', 'conversation']) {
    assert.ok(!(name in client), name);
  }
  fake.operations['read'] = () => ({ json: true });
  assert.equal(await client.run('read'), true);
  const job = await client.startJob('report');
  assert.equal(isFinal((await job.state()).state), false);
  assert.equal((await client.job(job.id).state()).id, job.id);
  await job.cancel();
  fake.onStream = stream => stream.send('ready', { present: true, page: bram, refused: [] }, '1');
  const scope = { name: 'case', key: ada };
  let ready = false, noticed = false;
  const subscription = client.follow({ scopes: [scope] }, {
    onReady: () => { ready = true; }, onPresence: change => { noticed = change.key === ada; },
  });
  await until(() => ready);
  subscription.setPresence({ activity: 'editing' });
  fake.lastStream.send('presence', { scope: scope.name, key: ada });
  await until(() => noticed && fake.callsTo('presence').length);
  subscription.close();
  client.endSession();
  await assert.rejects(client.run('read'), { code: 'sign_in' });
});

test('unsupported core options fail before sending anything, including from untyped JavaScript', async t => {
  const options = { url: fake.apiUrl, site: 'customers', clientId: 'portaqor' };
  const full = { ...options, jobStorage: () => sessionStorage };
  assert.throws(() => createClient(full), { code: 'invalid' });
  const client = createClient(options);
  t.after(() => client.close());
  const topics = { messages: true, notifications: ['alert'] };
  assert.throws(() => client.follow(topics, { onMessage() {} }), { code: 'invalid' });
  const start = { remember: 'backup', retry: false };
  await assert.rejects(client.startJob('report', {}, start), { code: 'invalid' });
  assert.equal(fake.calls.length + fake.tokenRequests.length, 0);
});
