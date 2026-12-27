import assert from 'node:assert/strict';
import { test } from 'node:test';
import { SavedJobs } from '../../src/saved.ts';
import { bram } from '../fake-server.ts';
import { connect, fake, setup } from './page.ts';

setup();

function tab() {
  const data = new Map<string, string>();
  return {
    data,
    jobStorage: () => ({
      getItem: (key: string) => data.get(key) ?? null,
      setItem: (key: string, value: string) => { data.set(key, value); },
      removeItem: (key: string) => { data.delete(key); },
    }),
  };
}

test('remembering in memory is private to the client and finishing an older report cannot erase a newer one', async () => {
  const client = connect({ clientId: undefined });
  const start = () => client.startJob('case.report', {}, { remember: 'report' });
  const first = await start();
  const second = await start();
  client.forgetJob('report', first);
  assert.equal((await client.resumeJob('report'))?.key, second.key);
  assert.equal(await connect({ clientId: undefined }).resumeJob('report'), undefined);
  client.forgetJob('report', second);
  assert.equal(await client.resumeJob('report'), undefined);
});

test('a visitor opts into tab storage, with isolation by backend, site, visitor and slot', async () => {
  const { jobStorage, data } = tab();
  const options = { clientId: undefined, jobStorage };
  const visitor = connect(options);
  const job = await visitor.startJob('case.report', {}, { remember: 'report' });
  visitor.close();
  const next = connect(options);
  assert.equal(await connect({ ...options, site: 'partners' }).resumeJob('report'), undefined);
  assert.equal(await connect({ ...options, url: fake.apiUrl + '/other' }).resumeJob('report'), undefined);
  assert.equal(await next.resumeJob('another'), undefined);
  const recovered = await next.resumeJob('report');
  assert.equal(recovered?.key, job.key);
  assert.equal(recovered?.id, job.id);
  assert.equal(fake.tokenRequests.length, 0);
  assert.equal(await connect({ jobStorage }).resumeJob('report'), undefined);
  next.forgetJob('report', job);
  assert.equal(data.size, 0);
});

test('signed-in slots never store the token or idempotency key and do not cross users', async () => {
  const { jobStorage, data } = tab();
  const client = connect({ jobStorage });
  const job = await client.startJob('case.import', {}, { remember: 'upload' });
  const call = fake.callsTo('jobs/case.import')[0]!;
  const stored = JSON.stringify([...data]);
  assert.ok(stored.includes(job.id));
  assert.ok(!stored.includes(call.headers['authorization']!.slice(7)));
  assert.ok(!stored.includes(call.headers['idempotency-key']!));
  client.close();
  const next = connect({ jobStorage });
  assert.equal((await next.resumeJob('upload'))?.id, job.id);
  next.close();
  fake.user = bram;
  assert.equal(await connect({ jobStorage }).resumeJob('upload'), undefined);
});

test('a portal sign-out clears saved jobs', async () => {
  const { jobStorage, data } = tab();
  const client = connect({ jobStorage });
  await client.startJob('case.import', {}, { remember: 'upload' });
  assert.equal(data.size, 1);
  fake.user = null;
  await assert.rejects(connect({ jobStorage }).resumeJob('upload'), { code: 'sign_in' });
  assert.equal(data.size, 0);
});

test('unavailable storage falls back to memory and never fails a successful job', async () => {
  let warnings = 0;
  const client = connect({ clientId: undefined, jobStorage: () => { throw new Error('disabled'); }, onStorageError: () => warnings++ });
  const job = await client.startJob('case.report', {}, { remember: 'report' });
  assert.equal((await client.resumeJob('report'))?.id, job.id);
  assert.ok(warnings);
});

test('malformed stored handles never become requests and are discarded', async () => {
  const { jobStorage, data } = tab();
  const warnings: string[] = [];
  const client = connect({ clientId: undefined, jobStorage, onStorageError: error => warnings.push(error.code) });
  const job = await client.startJob('case.report', {}, { remember: 'report' });
  for (const [name, text] of data) data.set(name, text.replace(job.key!, 'untrusted'));
  assert.equal(await client.resumeJob('report'), undefined);
  assert.deepEqual(warnings, ['invalid']);
  assert.equal(data.size, 0);
  assert.equal(fake.calls.length, 1);
});

test('a late sign-out does not erase the next user’s saved jobs', () => {
  const { jobStorage } = tab();
  const options = { url: fake.apiUrl, clientId: 'site', site: 'customers', jobStorage };
  const old = new SavedJobs(fake.apiUrl, options);
  const next = new SavedJobs(fake.apiUrl, options);
  old.owner = 'previous';
  next.owner = 'current';
  const client = connect();
  old.starting('upload')(client.job(bram));
  next.starting('import')(client.job(bram));
  old.clear(true);
  assert.equal(next.get('import')?.id, bram);
});

test('ending a visitor session removes its remembered key and stops future work', async () => {
  const { jobStorage, data } = tab();
  const client = connect({ clientId: undefined, jobStorage });
  await client.startJob('case.report', {}, { remember: 'report' });
  assert.equal(data.size, 1);
  client.endSession();
  assert.equal(data.size, 0);
  await assert.rejects(client.resumeJob('report'), { code: 'sign_in' });
});
