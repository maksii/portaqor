import assert from 'node:assert/strict';
import { test } from 'node:test';
import { SavedJobs } from '../../src/saved.ts';
import { times } from '../../src/time.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, setup, until, wait } from './page.ts';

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

test('confirmed signed-in slots contain neither the token nor the idempotency key and do not cross users', async () => {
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

test('two applications can use the same portal and tab without sharing a visitor key', async () => {
  const { jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const first = connect({ ...options, sessionScope: 'cases' });
  const second = connect({ ...options, sessionScope: 'orders' });
  const report = await first.startJob('case.report', {}, { remember: 'report' });
  assert.equal(await second.resumeJob('report'), undefined);
  const another = await second.startJob('case.report', {}, { remember: 'report' });
  first.endSession();
  assert.equal((await connect({ ...options, sessionScope: 'orders' }).resumeJob('report'))?.key, another.key);
  assert.notEqual(another.key, report.key);
  assert.equal(await connect(options).resumeJob('report'), undefined);
});

test('the latest start in a shared tab wins even when an older client finishes last', () => {
  const { jobStorage } = tab();
  const storage = jobStorage();
  const options = { url: fake.apiUrl, clientId: 'site', site: 'customers', jobStorage: () => storage };
  const first = new SavedJobs(fake.apiUrl, options);
  const second = new SavedJobs(fake.apiUrl, { ...options, jobStorage: () => storage });
  first.owner = second.owner = 'same';
  const client = connect();
  const late = first.starting('job');
  const current = client.job(crypto.randomUUID());
  second.starting('job')(current);
  late(client.job(bram));
  assert.equal(first.get('job')?.id, current.id);
  const cancelled = first.starting('other');
  second.forget('other');
  cancelled(client.job(bram));
  assert.equal(second.get('other'), undefined);
});

test('one broken slot does not destroy a valid visitor job in the same tab', async () => {
  const { jobStorage, data } = tab();
  const warnings: string[] = [];
  const options = { clientId: undefined, jobStorage, onStorageError: (error: Error) => warnings.push(error.message) };
  const client = connect(options);
  const first = await client.startJob('case.report', {}, { remember: 'valid' });
  const second = await client.startJob('case.report', {}, { remember: 'broken' });
  for (const [name, text] of data) data.set(name, text.replace(second.key!, 'untrusted'));
  const next = connect(options);
  assert.equal(await next.resumeJob('broken'), undefined);
  assert.equal((await next.resumeJob('valid'))?.key, first.key);
  assert.equal(warnings.length, 1);
  assert.ok(!JSON.stringify([...data]).includes('untrusted'));
});

test('a permanently refused job drops only its own remembered handle', async () => {
  const { jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const client = connect(options);
  const expired = await client.startJob('case.report', {}, { remember: 'report' });
  const old = await client.startJob('case.report', {}, { remember: 'other' });
  const latest = await client.startJob('case.report', {}, { remember: 'other' });
  fake.jobs.delete(expired.id);
  fake.jobs.delete(old.id);
  const next = connect(options);
  const resumed = await next.resumeJob('report');
  assert.ok(resumed);
  await assert.rejects(resumed.finished(), { code: 'denied' });
  assert.equal(await client.resumeJob('report'), undefined);
  await assert.rejects(old.state(), { code: 'denied' });
  assert.equal((await next.resumeJob('other'))?.id, latest.id);
  fake.jobs.delete(latest.id);
  await assert.rejects(latest.state(), { code: 'denied' });
  assert.equal(await next.resumeJob('other'), undefined);
});

test('a temporary storage failure never erases another user’s saved jobs', () => {
  const { jobStorage } = tab();
  const storage = jobStorage();
  const options = { url: fake.apiUrl, clientId: 'site', site: 'customers', jobStorage };
  const next = new SavedJobs(fake.apiUrl, options);
  const old = new SavedJobs(fake.apiUrl, { ...options, jobStorage: () => ({
    ...storage,
    getItem: () => { throw new Error('blocked'); },
  }) });
  old.owner = 'previous';
  next.owner = 'current';
  next.starting('import')(connect().job(bram));
  old.clear(true);
  assert.equal(next.get('import')?.id, bram);
});

test('visitor job keys with invalid types or header characters never reach a request', () => {
  const client = connect();
  for (const key of ['', 'secret\nheader', 'x'.repeat(44), null as unknown as string]) {
    assert.throws(() => client.job(bram, key), { code: 'invalid' });
  }
});

test('a late successful response cannot replace jobs saved by another user in the meantime', () => {
  const { jobStorage } = tab();
  const options = { url: fake.apiUrl, clientId: 'site', site: 'customers', jobStorage };
  const old = new SavedJobs(fake.apiUrl, options);
  const next = new SavedJobs(fake.apiUrl, options);
  old.owner = 'previous';
  next.owner = 'current';
  const client = connect();
  const late = old.starting('report');
  next.starting('import')(client.job(bram));
  late(client.job(crypto.randomUUID()));
  assert.equal(next.get('import')?.id, bram);
  assert.equal(old.get('report'), undefined);
});

test('a full store keeps unrelated jobs recoverable and sign-out still removes saved visitor keys', async () => {
  const { data, jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const first = await connect(options).startJob('a', {}, { remember: 'first' });
  const blocked = connect({ ...options, jobStorage: () => ({
    ...jobStorage(),
    setItem() { throw new Error('full'); },
  }) });
  const second = await blocked.startJob('b', {}, { remember: 'second' });
  assert.equal((await connect(options).resumeJob('first'))?.id, first.id);
  assert.equal((await blocked.resumeJob('second'))?.id, second.id);
  blocked.endSession();
  assert.equal(data.size, 0);
});

test('a saved legacy portal job can still complete after days away, and an aborted read never discards it', async t => {
  const { data, jobStorage } = tab();
  const id = crypto.randomUUID();
  const name = JSON.stringify(['portaqor.jobs', fake.apiUrl + '/v1/customers', 'portaqor']);
  data.set(name, JSON.stringify({ owner: fake.user, jobs: [['report', { id }]] }));
  const clock = Date.now;
  t.mock.method(Date, 'now', () => clock() + 2 * 86_400_000);
  fake.jobs.set(id, { id, version: 5, state: 'succeeded', result: { count: 42 } });
  const client = connect({ jobStorage });
  const job = await client.resumeJob('report');
  assert.ok(job);
  await assert.rejects(job.state({ signal: AbortSignal.abort() }), { name: 'AbortError' });
  const again = await client.resumeJob('report');
  assert.ok(again);
  assert.deepEqual((await again.finished()).result, { count: 42 });
  client.forgetJob('report', again);
  assert.equal(data.size, 0);
});

test('a closed or already aborted client cannot displace a pending start in the shared store', async () => {
  const { jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const page = connect(options);
  const other = connect(options);
  const start = page.startJob('report', {}, { remember: 'report' });
  await assert.rejects(other.startJob('report', {}, { remember: 'report', signal: AbortSignal.abort() }), { name: 'AbortError' });
  await assert.rejects(other.startJob('?', {}, { remember: 'report' }), { code: 'invalid' });
  other.close();
  await assert.rejects(other.startJob('report', {}, { remember: 'report' }), { code: 'closed' });
  const job = await start;
  page.close();
  const resumed = await connect(options).resumeJob('report');
  assert.ok(resumed);
  assert.equal(resumed.key, job.key);
  assert.equal((await resumed.state()).state, 'queued');
});

for (const clientId of ['portaqor', undefined]) {
  test(`a ${clientId ? 'signed-in' : 'visitor'} start survives reload before the answer without repeating the upload`, async () => {
    const { data, jobStorage } = tab();
    const options = { clientId, jobStorage };
    const first = connect(options);
    fake.onStart = () => ({ hang: true });
    const running = assert.rejects(first.startJob('case.report', { text: 'private draft' }, {
      remember: 'slot', file: new File(['secret contents'], 'secret.csv'),
    }), { code: 'closed' });
    await until(() => fake.calls.length === 1);
    first.close();
    await running;
    const start = fake.calls[0]!;
    const key = start.headers['idempotency-key']!;
    const stored = JSON.stringify([...data]);
    assert.ok(stored.includes(key));
    assert.ok(!stored.includes('private draft') && !stored.includes('secret'));
    if (clientId) assert.ok(!stored.includes(start.headers['authorization']!.slice(7)));
    const next = connect(options);
    let pending = 0;
    const onPending = () => { pending++; };
    assert.equal(await next.resumeJob('empty', onPending), undefined);
    assert.equal(pending, 0);
    assert.equal(await next.resumeJob('slot', onPending), undefined);
    assert.equal(pending, 1);
    const id = crypto.randomUUID();
    fake.jobs.set(id, { id, version: 1, state: 'running' });
    fake.onLookup = () => ({ json: { id } });
    const job = await next.resumeJob('slot', onPending);
    assert.equal(pending, 1);
    assert.ok(job);
    assert.equal(job.id, id);
    assert.equal(job.key, clientId ? undefined : key);
    assert.equal((await job.state()).state, 'running');
    assert.equal((await connect(options).resumeJob('slot'))?.id, id);
    const lookups = fake.callsTo('job-starts/case.report');
    assert.equal(lookups.length, 2);
    for (const call of lookups) {
      assert.deepEqual(call.json, {});
      assert.equal(call.headers['idempotency-key'], key);
      assert.equal(call.headers['portaqor-job-key'], clientId ? undefined : key);
      assert.equal(!!call.headers['authorization'], !!clientId);
    }
    assert.equal(fake.callsTo('jobs/case.report').length, 1);
    if (clientId) assert.ok(!JSON.stringify([...data]).includes(key));
  });
}

test('a refused retry after a lost response leaves the original start recoverable on reload', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  const id = crypto.randomUUID();
  fake.onStart = () => fake.calls.length === 1 ? { drop: true } : problem(401, 'sign_in');
  await assert.rejects(page.startJob('report', {}, { remember: 'slot' }), { code: 'sign_in' });
  page.close();
  const key = fake.calls[0]!.headers['idempotency-key'];
  fake.onLookup = call => call.headers['idempotency-key'] === key ? { json: { id } } : { status: 204 };
  assert.equal((await connect({ jobStorage }).resumeJob('slot'))?.id, id);
  assert.equal(fake.callsTo('jobs/report').length, 3);
});

test('a start refused because of another job leaves nothing to recover', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  fake.onStart = () => problem(409, 'conflict');
  await assert.rejects(page.startJob('report', {}, { remember: 'slot' }), { code: 'conflict' });
  let pending = false;
  assert.equal(await page.resumeJob('slot', () => { pending = true; }), undefined);
  assert.equal(pending, false);
});

test('a failed token request before dispatch leaves no pending start after a later refusal', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  const start = () => page.startJob('report', {}, { remember: 'slot' });
  fake.tokenAnswer = () => ({ drop: true });
  await assert.rejects(start(), { code: 'network' });
  assert.equal(fake.calls.length, 0);
  fake.tokenAnswer = undefined;
  fake.onStart = () => problem(400, 'invalid');
  await assert.rejects(start(), { code: 'invalid' });
  assert.equal(await page.resumeJob('slot', () => assert.fail('the only start was refused')), undefined);
  assert.equal(fake.callsTo('job-starts/report').length, 0);
});

test('recovering a start in the same page frees its key for a fresh run of the same job', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  const start = () => page.startJob('report', {}, { remember: 'slot' });
  const id = crypto.randomUUID();
  fake.onStart = () => ({ drop: true });
  await assert.rejects(start(), { code: 'network' });
  const key = fake.calls[0]!.headers['idempotency-key'];
  fake.onLookup = () => ({ json: { id } });
  assert.equal((await page.resumeJob('slot'))?.id, id);
  fake.onStart = call => ({ json: { id: call.headers['idempotency-key'] === key ? id : crypto.randomUUID() } });
  assert.notEqual((await start()).id, id);
});

test('a refused pending replacement leaves the previous confirmed job recoverable', async () => {
  const { jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const page = connect(options);
  const old = await page.startJob('report', {}, { remember: 'report' });
  fake.onStart = () => ({ hang: true });
  const running = assert.rejects(page.startJob('report', {}, { remember: 'report' }), { code: 'closed' });
  await until(() => fake.calls.length === 2);
  page.close();
  await running;
  const next = connect(options);
  assert.equal(await next.resumeJob('report'), undefined);
  fake.onLookup = () => problem(503, 'unavailable');
  await assert.rejects(next.resumeJob('report'), { code: 'unavailable' });
  fake.onLookup = () => problem(403, 'denied');
  await assert.rejects(next.resumeJob('report'), { code: 'denied' });
  assert.equal((await next.resumeJob('report'))?.id, old.id);
});

test('only the owner can look up an interrupted start, and a late lookup cannot overwrite a newer job', async () => {
  const { jobStorage } = tab();
  const first = connect({ jobStorage });
  const owner = fake.user;
  fake.onStart = () => ({ hang: true });
  const starting = assert.rejects(first.startJob('report', {}, { remember: 'slot' }), { code: 'closed' });
  await until(() => fake.calls.length === 1);
  first.close();
  await starting;
  fake.user = bram;
  const other = connect({ jobStorage });
  assert.equal(await other.resumeJob('slot'), undefined);
  assert.equal(fake.calls.length, 1);
  other.close();
  fake.user = owner;
  fake.onStart = undefined;
  let ready = false;
  fake.onLookup = async () => {
    await until(() => ready);
    return { json: { id: crypto.randomUUID() } };
  };
  const page = connect({ jobStorage });
  const lookup = page.resumeJob('slot', () => assert.fail('the replacement is already confirmed'));
  await until(() => fake.calls.length === 2);
  const newer = await page.startJob('report', {}, { remember: 'slot' });
  ready = true;
  assert.equal((await lookup)?.id, newer.id);
  assert.equal((await connect({ jobStorage }).resumeJob('slot'))?.id, newer.id);
});

test('invalid starts and malformed pending data cannot displace confirmed jobs or send lookups', async () => {
  const { data, jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const page = connect(options);
  const job = await page.startJob('report', {}, { remember: 'slot' });
  await assert.rejects(page.startJob('report', 1n, { remember: 'slot' }), { code: 'invalid' });
  await assert.rejects(page.startJob('report', {}, { remember: 'slot', key: job.key + ' ' }), { code: 'invalid' });
  for (const [name, text] of data) {
    const record = JSON.parse(text);
    record.jobs[0][1].start = { type: '../jobs', key: job.key };
    record.jobs.push(['bad', { start: { type: 'report', key: 'bad' } }]);
    data.set(name, JSON.stringify(record));
  }
  assert.equal((await page.resumeJob('slot'))?.id, job.id);
  assert.equal(await page.resumeJob('bad'), undefined);
  assert.equal(fake.calls.length, 1);
});

test('a refused start removes pending data, and an unpersisted start never triggers lookup', async () => {
  const { data, jobStorage } = tab();
  const page = connect({ clientId: undefined, jobStorage });
  const job = await page.startJob('report', {}, { remember: 'slot' });
  fake.onStart = () => problem(400, 'invalid');
  await assert.rejects(page.startJob('report', {}, { remember: 'slot' }), { code: 'invalid' });
  assert.equal((await page.resumeJob('slot'))?.id, job.id);
  for (const text of data.values()) assert.equal(JSON.parse(text).jobs[0][1].start, undefined);
  fake.onStart = () => ({ hang: true });
  const memory = connect({ clientId: undefined });
  const controller = new AbortController();
  const running = assert.rejects(memory.startJob('report', {}, { remember: 'slot', signal: controller.signal }), { name: 'AbortError' });
  await until(() => fake.calls.length === 3);
  controller.abort();
  await running;
  assert.equal(await memory.resumeJob('slot'), undefined);
  assert.equal(fake.callsTo('job-starts/report').length, 0);
});

test('storage filling up after dispatch preserves a recoverable start and unrelated handles', async () => {
  const { jobStorage } = tab();
  const options = { clientId: undefined, jobStorage };
  const existing = await connect(options).startJob('a', {}, { remember: 'first' });
  const storage = jobStorage();
  let writes = 0;
  const page = connect({ ...options, jobStorage: () => ({
    ...storage,
    setItem(name, text) {
      if (++writes > 1) throw new Error('full');
      storage.setItem(name, text);
    },
  }) });
  const job = await page.startJob('b', {}, { remember: 'second' });
  page.close();
  fake.onLookup = () => ({ json: { id: job.id } });
  const next = connect(options);
  assert.equal((await next.resumeJob('first'))?.id, existing.id);
  assert.equal((await next.resumeJob('second'))?.id, job.id);
});

test('a refused explicit retry after reload cannot discard the pending start for that key', async () => {
  const { jobStorage } = tab();
  const options = { jobStorage };
  const page = connect(options);
  const key = crypto.randomUUID();
  const start = { remember: 'slot', key };
  fake.onStart = () => ({ drop: true });
  await assert.rejects(page.startJob('report', {}, start), { code: 'network' });
  page.close();
  const retry = connect(options);
  fake.onStart = () => problem(401, 'sign_in');
  await assert.rejects(retry.startJob('report', {}, start), { code: 'sign_in' });
  const id = crypto.randomUUID();
  fake.onLookup = call => call.headers['idempotency-key'] === key ? { json: { id } } : { status: 204 };
  assert.equal((await retry.resumeJob('slot'))?.id, id);
});

test('a late refusal cannot discard an interrupted retry with the same explicit key', async () => {
  const { jobStorage } = tab();
  const first = connect({ jobStorage });
  const retry = connect({ jobStorage });
  const options = { remember: 'slot', key: crypto.randomUUID() };
  fake.onStart = async () => {
    if (fake.calls.length > 1) return { hang: true };
    await until(() => fake.calls.length === 2);
    return problem(403, 'denied');
  };
  const refused = assert.rejects(first.startJob('report', {}, options), { code: 'denied' });
  await until(() => fake.calls.length === 1);
  const interrupted = assert.rejects(retry.startJob('report', {}, options), { code: 'closed' });
  await refused;
  retry.close();
  await interrupted;
  const id = crypto.randomUUID();
  fake.onLookup = call => call.headers['idempotency-key'] === options.key ? { json: { id } } : { status: 204 };
  assert.equal((await connect({ jobStorage }).resumeJob('slot'))?.id, id);
});

test('a refused explicit duplicate during sign-in leaves its interrupted sibling recoverable', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  const key = crypto.randomUUID();
  const start = () => page.startJob('report', {}, { remember: 'slot', key });
  fake.onStart = () => fake.calls.length === 1 ? { hang: true } : problem(403, 'denied');
  const interrupted = assert.rejects(start(), { code: 'closed' });
  await assert.rejects(start(), { code: 'denied' });
  page.close();
  await interrupted;
  const id = crypto.randomUUID();
  fake.onLookup = call => call.headers['idempotency-key'] === key ? { json: { id } } : { status: 204 };
  assert.equal((await connect({ jobStorage }).resumeJob('slot'))?.id, id);
});

test('a rate limit keeps the retry key but only an earlier lost answer needs recovery', async () => {
  const { jobStorage } = tab();
  const page = connect({ jobStorage });
  const start = () => page.startJob('report', {}, { remember: 'slot' });
  fake.onStart = () => fake.calls.length === 2 ? { drop: true } : problem(429, 'limited');
  await assert.rejects(start(), { code: 'limited' });
  assert.equal(await page.resumeJob('slot', () => assert.fail('the only start was rate limited')), undefined);
  assert.equal(fake.calls.length, 1);
  await assert.rejects(start(), { code: 'limited' });
  assert.equal(new Set(fake.calls.map(call => call.headers['idempotency-key'])).size, 1);
  const id = crypto.randomUUID();
  fake.onLookup = () => ({ json: { id } });
  assert.equal((await connect({ jobStorage }).resumeJob('slot'))?.id, id);
});

test('one call with wait returns a start that is confirmed long after its answer was lost', async () => {
  Object.assign(times, { resume: 10, resumeMost: 40 });
  const { jobStorage } = tab();
  fake.onStart = () => ({ drop: true });
  const lost = connect({ jobStorage });
  await assert.rejects(lost.startJob('case.import', {}, { remember: 'upload' }), { code: 'network', outcome: 'unknown' });
  lost.close();
  const key = fake.callsTo('jobs/case.import')[0]!.headers['idempotency-key'];
  const starts = fake.callsTo('jobs/case.import').length;
  let lookups = 0, pending = 0;
  fake.onLookup = call => {
    assert.equal(call.headers['idempotency-key'], key);
    lookups++;
    if (lookups === 2) return problem(503, 'unavailable', {}, { 'Retry-After': '0' });
    return lookups < 5 ? { status: 204 } : { json: { id: ada } };
  };
  const client = connect({ jobStorage });
  const job = await client.resumeJob('upload', { wait: true, onPending: () => pending++ });
  assert.equal(job?.id, ada);
  assert.equal(pending, 1);
  assert.equal(lookups, 5);
  assert.equal(fake.callsTo('jobs/case.import').length, starts);
  assert.equal((await client.resumeJob('upload'))?.id, ada);
  assert.equal(lookups, 5);
});

test('waiting for a start ends with the signal, the session, a refusal or a forgotten name', async () => {
  Object.assign(times, { resume: 10, resumeMost: 40 });
  const unresolved = async () => {
    const { jobStorage } = tab();
    fake.onStart = () => ({ drop: true });
    const client = connect({ jobStorage });
    await assert.rejects(client.startJob('case.import', {}, { remember: 'upload' }));
    return client;
  };
  let lookups = 0;
  fake.onLookup = () => { lookups++; return { status: 204 }; };

  const aborted = await unresolved();
  const controller = new AbortController();
  const reason = new Error('left');
  const waiting = assert.rejects(aborted.resumeJob('upload', { wait: true, signal: controller.signal }), reason);
  await until(() => lookups > 1);
  controller.abort(reason);
  await waiting;
  const before = lookups;
  await wait(100);
  assert.equal(lookups, before);

  const ended = await unresolved();
  const closing = assert.rejects(ended.resumeJob('upload', { wait: true }), { code: 'closed' });
  await until(() => lookups > before);
  ended.close();
  await closing;

  const forgotten = await unresolved();
  const count = lookups;
  const gone = forgotten.resumeJob('upload', { wait: true });
  await until(() => lookups > count);
  forgotten.forgetJob('upload');
  assert.equal(await gone, undefined);

  const refused = await unresolved();
  fake.onLookup = () => problem(403, 'denied');
  await assert.rejects(refused.resumeJob('upload', { wait: true }), { code: 'denied' });
  assert.deepEqual(refused.rememberedJobs(), []);
});

test('with name disclosure enabled an empty slot and the list of names send nothing, not even for a token', async () => {
  const { jobStorage } = tab();
  const client = connect({ jobStorage, revealJobNamesBeforeSignIn: true });
  assert.equal(await client.resumeJob('upload'), undefined);
  assert.equal(await client.resumeJob('upload', { wait: true }), undefined);
  assert.deepEqual(client.rememberedJobs(), []);
  assert.equal(fake.tokenRequests.length, 0);

  await client.startJob('case.import', {}, { remember: 'upload' });
  await client.startJob('case.report', {}, { remember: 'report' });
  client.close();
  assert.deepEqual(client.rememberedJobs(), []);
  const [calls, tokens] = [fake.calls.length, fake.tokenRequests.length];
  const next = connect({ jobStorage, revealJobNamesBeforeSignIn: true });
  assert.deepEqual(next.rememberedJobs().sort(), ['report', 'upload']);
  assert.deepEqual([fake.calls.length, fake.tokenRequests.length], [calls, tokens]);

  // The names of an earlier user go as soon as somebody else is known, and open nothing.
  fake.user = bram;
  const other = connect({ jobStorage, revealJobNamesBeforeSignIn: true });
  assert.equal(await other.resumeJob('upload'), undefined);
  assert.deepEqual(other.rememberedJobs(), []);
});

test('a pending start can be recovered without opting in to tab storage', async () => {
  const client = connect();
  fake.onStart = () => ({ drop: true });
  await assert.rejects(client.startJob('report', {}, { remember: 'slot' }), { code: 'network' });
  assert.deepEqual(client.rememberedJobs(), ['slot']);
  fake.onLookup = () => ({ json: { id: ada } });
  assert.equal((await client.resumeJob('slot', { wait: true }))?.id, ada);
});

test('a resumed job reads reasons, structured details and failed item keys without storing them in the tab', async () => {
  const { jobStorage, data } = tab();
  const first = connect({ jobStorage });
  const job = await first.startJob('import', {}, { remember: 'upload' });
  first.close();
  const issue = { reason: 'lines_closed', details: { lines: [2, 4] }, failures: [{ index: 1, reason: 'Closed', key: 'line_closed' }] };
  fake.updateJob(job.id, { state: 'partly_succeeded', ...issue });
  const resumed = await connect({ jobStorage }).resumeJob('upload');
  const { reason, details, failures } = await resumed!.finished();
  assert.deepEqual({ reason, details, failures }, issue);
  assert.ok(!JSON.stringify([...data]).includes('closed'));
});
