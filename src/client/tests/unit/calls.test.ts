import assert from 'node:assert/strict';
import { test } from 'node:test';
import { newKey, PortaqorError, version } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { Transport } from '../../src/transport.ts';
import { ada, problem, type Answer } from '../../testing/index.ts';
import { connect, fake, reported, setup, until, wait } from './page.ts';

setup();

/** Answers one call after the other from a list, then always with the last entry. */
function answers(...list: Answer[]) {
  let next = 0;
  return () => list[Math.min(next++, list.length - 1)] as Answer;
}

const fails = (code: string, more: object = {}) => (error: unknown) => {
  assert.ok(error instanceof PortaqorError);
  assert.equal(error.code, code);
  for (const [name, value] of Object.entries(more)) {
    assert.deepEqual(error[name as keyof PortaqorError], value);
  }
  return true;
};

test('a call carries token, version, key, information and input', async () => {
  fake.operations['case.update'] = () => ({ json: { title: 'Pump' } });
  const client = connect({ information: { page: '/cases', city: 'Köln 😀' } });

  assert.deepEqual(await client.run('case.update', { title: 'Pump' }), { title: 'Pump' });

  const [call] = fake.callsTo('operations/case.update');
  assert.ok(call);
  assert.match(call.headers['authorization'] ?? '', /^Bearer [\w-]+\.[\w-]+\.[\w-]+$/);
  assert.equal(call.headers['portaqor-client'], version);
  assert.match(call.headers['idempotency-key'] ?? '', /^[\w-]{43}$/);
  assert.equal(call.headers['portaqor-job-key'], undefined);
  assert.equal(call.headers['content-type'], 'application/json');
  assert.match(call.headers['portaqor-info'] ?? '', /^[\x20-\x7e]+$/);
  assert.deepEqual(JSON.parse(call.headers['portaqor-info'] ?? ''), { page: '/cases', city: 'Köln 😀' });
  assert.deepEqual(call.json, { title: 'Pump' });
});

test('a file follows the input as the second part', async () => {
  fake.operations['case.files.upload'] = () => ({ json: { id: 'f1' } });
  await connect().run('case.files.upload', { recordId: ada }, { file: new File(['hello'], 'note.txt') });
  const [call] = fake.callsTo('operations/case.files.upload');
  assert.deepEqual(call?.parts, ['input', 'file']);
  assert.deepEqual(call?.json, { recordId: ada });
  assert.match(call?.body ?? '', /filename="note.txt"[^]*hello/);
});

test('a download returns a file with a harmless name and type', async () => {
  fake.operations['case.files.download'] = () => ({
    headers: { 'Content-Type': 'text/html', 'Content-Disposition': `attachment; filename="..\\\\..\\\\a.html"` },
    text: '<script>alert(1)</script>',
  });
  const file = await connect().download('case.files.download', { fileId: 'f1' });
  assert.equal(file.name, '_.._a.html');
  assert.equal(file.type, 'application/octet-stream');
  assert.equal(await file.text(), '<script>alert(1)</script>');
});

test('a download without a file is an error, and a JSON file is a file', async () => {
  const client = connect();
  fake.operations['x'] = () => ({ json: { code: 'already_done' } });
  await assert.rejects(client.download('x'), fails('already_done', { status: 200 }));
  fake.operations['x'] = () => ({ json: { title: 'Pump' } });
  await assert.rejects(client.download('x'), fails('failed'));
  fake.operations['x'] = () => ({ headers: { 'Content-Disposition': 'attachment; filename="a.json"' }, text: '{}' });
  assert.equal((await client.download('x')).name, 'a.json');
});

test('every error of the server arrives with its details', async () => {
  const codes: [number, string][] = [
    [400, 'invalid'], [403, 'denied'], [409, 'conflict'], [409, 'outcome_unknown'], [413, 'too_large'],
    [415, 'wrong_type'], [422, 'key_reused'], [429, 'limited'], [500, 'failed'], [503, 'unavailable'], [409, 'of_the_future'],
  ];
  const client = connect();
  for (const [status, code] of codes) {
    fake.calls = [];
    fake.operations['x'] = () => problem(status, code);
    await assert.rejects(client.run('x'), fails(code, { status, reference: '7KQ2-M4XD', message: `Title of ${code}`, retryAfter: undefined }));
    assert.equal(fake.calls.length, 1, `${code} must not be repeated`);
  }
  fake.operations['x'] = () => problem(400, 'invalid', { errors: { title: ['Enter a title.'] } });
  await assert.rejects(client.run('x'), fails('invalid', { fields: { title: ['Enter a title.'] } }));
  fake.operations['x'] = () => problem(429, 'limited', {}, { 'Retry-After': '7' });
  await assert.rejects(client.run('x'), fails('limited', { retryAfter: 7 }));
});

test('an answer that is not from Portaqor still gives a usable error', async () => {
  const html = { 'Content-Type': 'text/html' };
  const client = connect();
  const cases: [Answer, string][] = [
    [{ status: 403, headers: html, text: '<b>Firewall</b>' }, 'denied'],
    [{ status: 413, headers: html, text: '' }, 'too_large'],
    [{ status: 500, headers: html, text: '<b>' }, 'failed'],
    [{ status: 502, headers: html, text: '<b>' }, 'network'],
    [{ status: 418, text: '{ broken' }, 'failed'],
    [{ status: 400, json: { code: { evil: 1 }, title: 7, reference: [], errors: { a: 'b', c: [1, 'd'] } } }, 'invalid'],
    [{ status: 200, headers: html, text: 'Sign in to the network' }, 'failed'],
  ];
  for (const [answer, code] of cases) {
    fake.operations['x'] = () => answer;
    await assert.rejects(client.run('x'), fails(code, { reference: undefined }));
  }
  fake.operations['x'] = () => ({ status: 400, json: { errors: { a: 'b', c: [1, 'd'], __proto__: null } } });
  await assert.rejects(client.run('x'), fails('invalid', { fields: { c: ['d'] } }));
});

test('hostile member names do not reach a prototype', async () => {
  fake.operations['x'] = () => ({ status: 400, text: '{"code":"invalid","errors":{"__proto__":["polluted"]}}' });
  await assert.rejects(connect().run('x'), fails('invalid'));
  assert.equal(({} as Record<string, unknown>)['0'], undefined);
});

test('lost connections, 503 and a running request are repeated with the same key', async () => {
  const temporary = problem(503, 'unavailable', {}, { 'Retry-After': '0' });
  fake.operations['x'] = answers({ drop: true }, temporary, problem(409, 'in_progress'), problem(409, 'in_progress'), { json: 1 });
  assert.equal(await connect().run('x', { a: 1 }), 1);
  const keys = fake.callsTo('operations/x').map(call => call.headers['idempotency-key']);
  assert.equal(keys.length, 5);
  assert.equal(new Set(keys).size, 1);
});

test('a repeat waits as long as the server says, and not at all when that is too long', async () => {
  fake.operations['x'] = answers(problem(503, 'unavailable', {}, { 'Retry-After': '1' }), { json: 1 });
  const client = connect();
  const started = performance.now();
  await client.run('x');
  assert.ok(performance.now() - started >= 990);

  fake.calls = [];
  fake.operations['x'] = answers(problem(503, 'unavailable', {}, { 'Retry-After': '31' }), { json: 1 });
  await assert.rejects(client.run('x'), fails('unavailable', { retryAfter: 31 }));
  assert.equal(fake.calls.length, 1);
});

test('the unknown end of an interrupted call is never repeated', async () => {
  fake.operations['x'] = answers({ drop: true }, problem(409, 'outcome_unknown'), { json: 1 });
  await assert.rejects(connect().run('x'), fails('outcome_unknown'));
  assert.equal(fake.calls.length, 2);
});

test('a server that does not answer or stops in the middle counts as a lost connection', async () => {
  fake.operations['x'] = answers({ hang: true }, { headers: { 'Content-Length': '100' }, text: '{"a":' }, { json: 1 });
  assert.equal(await connect().run('x', {}, { attemptTimeout: 0.06 }), 1);
  fake.operations['x'] = () => ({ hang: true });
  await assert.rejects(connect().run('x', {}, { timeout: 0.02 }), fails('network', { status: 0 }));
});

test('a double click does the work once', async () => {
  const done = new Map<string, number>();
  let work = 0;
  fake.operations['x'] = async call => {
    const key = call.headers['idempotency-key'] ?? '';
    if (done.has(key)) {
      return done.get(key) === 0 ? problem(409, 'in_progress') : { json: done.get(key) };
    }
    done.set(key, 0);
    await wait(30);
    done.set(key, ++work);
    return { json: work };
  };
  const client = connect();
  assert.deepEqual(await Promise.all([client.run('x', { a: 1 }), client.run('x', { a: 1 })]), [1, 1]);
  assert.equal(await client.run('x', { a: 1 }), 2, 'a later call is new work');
  assert.deepEqual(await Promise.all([client.run('x', { a: 1 }), client.run('x', { a: 2 })]), [3, 4]);
});

test('a second click has the same key only while the first call runs', async () => {
  fake.operations['x'] = async () => {
    await wait(30);
    return { json: {} };
  };
  const client = connect();
  const keys = () => fake.calls.map(call => call.headers['idempotency-key']);

  await Promise.all([client.run('x', { a: 1 }), client.run('x', { a: 1 })]);
  assert.equal(keys()[1], keys()[0]);

  // The first call has its answer: the same content is new work, so a page makes its button inactive meanwhile.
  await client.run('x', { a: 1 });
  assert.notEqual(keys()[2], keys()[0]);
});

test('the same content sent again after a lost connection has the same key, after an answer a new one', async () => {
  const client = connect();
  const key = () => fake.calls.at(-1)?.headers['idempotency-key'];
  fake.operations['x'] = () => ({ drop: true });
  await assert.rejects(client.run('x', { a: 1 }), fails('network'));
  const first = key();
  fake.operations['x'] = () => problem(409, 'outcome_unknown');
  await assert.rejects(client.run('x', { a: 1 }), fails('outcome_unknown'));
  assert.equal(key(), first);
  await assert.rejects(client.run('x', { a: 1 }), fails('outcome_unknown'));
  assert.notEqual(key(), first);
});

test('a key of the page is used as it is', async () => {
  const key = newKey();
  fake.operations['x'] = () => ({ json: {} });
  await connect().run('x', {}, { key });
  assert.equal(fake.calls[0]?.headers['idempotency-key'], key);
});

test('work that an earlier attempt has done gives undefined, but a result member named code is a result', async () => {
  const client = connect();
  fake.operations['x'] = () => ({ json: { status: 200, code: 'already_done', reference: 'R' } });
  assert.equal(await client.run('x'), undefined);
  fake.operations['x'] = () => ({ json: { code: 'already_done', invoice: 7 } });
  assert.deepEqual(await client.run('x'), { code: 'already_done', invoice: 7 });
  fake.operations['x'] = () => ({ status: 204 });
  assert.equal(await client.run('x'), undefined);
});

test('an abort ends the call with its own reason, also while it waits', async () => {
  const client = connect();
  const reason = new Error('Dialog closed');
  await assert.rejects(client.run('x', {}, { signal: AbortSignal.abort(reason) }), reason);
  assert.equal(fake.calls.length, 0);

  fake.operations['x'] = () => ({ hang: true });
  const controller = new AbortController();
  const running = assert.rejects(client.run('x', {}, { signal: controller.signal }), reason);
  await wait(30);
  controller.abort(reason);
  await running;

  times.retry = 10_000;
  fake.operations['x'] = () => ({ drop: true });
  const second = new AbortController();
  const waiting = assert.rejects(client.run('x', {}, { signal: second.signal }), reason);
  await wait(30);
  second.abort(reason);
  await waiting;
});

test('names, IDs and information of the page cannot change the address or the headers', async () => {
  const client = connect();
  for (const name of ['', '../jobs', 'a/b', 'A', 'a?b', 'a%2fb', '.a', 'x'.repeat(64)]) {
    await assert.rejects(client.run(name), fails('invalid'));
    await assert.rejects(client.startJob(name), fails('invalid'));
    await assert.rejects(client.download(name), fails('invalid'));
    assert.throws(() => connect({ site: name }), fails('invalid'));
  }
  for (const id of ['', '..', `${ada}/cancel`, `${ada}?a`, `{${ada}}`]) {
    assert.throws(() => client.job(id), fails('invalid'));
  }
  assert.throws(() => connect({ information: { page: 'x'.repeat(2048) } }), fails('invalid'));
  assert.equal(fake.calls.length, 0);
});

test('jobs can be started, read, answered, cancelled and listed', async () => {
  const client = connect();
  const job = await client.startJob('case.import', { count: 3 }, { file: new Blob(['a,b']) });
  assert.equal(job.key, undefined);
  assert.deepEqual(fake.callsTo('jobs/case.import')[0]?.parts, ['input', 'file']);
  assert.equal((await job.state()).state, 'queued');
  assert.deepEqual((await client.jobs()).map(state => state.id), [job.id]);
  await job.sendInput('approval', { yes: true });
  await job.cancel();
  const [answer] = fake.callsTo(`jobs/${job.id}/input`);
  assert.deepEqual(answer?.json, { name: 'approval', value: { yes: true } });
  assert.match(answer?.headers['idempotency-key'] ?? '', /^[\w-]{43}$/);
  assert.match(fake.callsTo(`jobs/${job.id}/cancel`)[0]?.headers['idempotency-key'] ?? '', /^[\w-]{43}$/);
});

test('a page can tell and follow a job that was running already', async () => {
  const client = connect();
  const job = await client.startJob('case.import');
  assert.equal(job.existing, false);
  fake.onStart = () => ({ json: { id: job.id, existing: true } });
  const second = await client.startJob('case.import');
  assert.deepEqual([second.id, second.existing], [job.id, true]);
  assert.equal((await second.state()).state, 'queued');
});

test('a visitor needs no token, and the key of the call opens the job', async () => {
  const visitor = connect({ clientId: undefined });
  const job = await visitor.startJob('case.report');
  const [start] = fake.callsTo('jobs/case.report');
  assert.equal(start?.headers['authorization'], undefined);
  assert.equal(start?.headers['portaqor-job-key'], undefined);
  assert.match(job.key ?? '', /^[\w-]{43}$/);
  assert.equal(start?.headers['idempotency-key'], job.key);

  await visitor.job(job.id, job.key).cancel();
  const [cancel] = fake.callsTo(`jobs/${job.id}/cancel`);
  assert.equal(cancel?.headers['portaqor-job-key'], job.key);
  assert.notEqual(cancel?.headers['idempotency-key'], job.key);

  // A user who has signed in meanwhile still opens the job with the key, and never with both.
  await connect().job(job.id, job.key).state();
  assert.equal(fake.calls.at(-1)?.headers['authorization'], undefined);
  assert.equal(fake.tokenRequests.length, 0);
});

test('a closed client refuses everything and ends running calls', async () => {
  fake.operations['x'] = () => ({ hang: true });
  const client = connect();
  const running = assert.rejects(client.run('x'), fails('closed'));
  await wait(30);
  client.close();
  await running;
  await assert.rejects(client.run('x'), fails('closed'));
  assert.throws(() => client.follow({ jobs: [ada] }, {}), fails('closed'));
});

test('an HTTP date in Retry-After uses the server clock and prevents an early retry', async () => {
  fake.operations['x'] = () => problem(503, 'unavailable', {}, {
    Date: 'Thu, 01 Jan 1970 00:00:00 GMT',
    'Retry-After': 'Thu, 01 Jan 1970 00:01:00 GMT',
  });
  await assert.rejects(connect().run('x'), fails('unavailable', { retryAfter: 60 }));
  assert.equal(fake.calls.length, 1);
});

test('an abort with a PortaqorError still retains the idempotency key', async () => {
  const client = connect();
  const controller = new AbortController();
  const reason = new PortaqorError('closed');
  fake.operations['x'] = () => {
    controller.abort(reason);
    return { hang: true };
  };
  await assert.rejects(client.run('x', {}, { signal: controller.signal }), reason);
  fake.operations['x'] = () => ({ json: {} });
  await client.run('x');
  const keys = fake.callsTo('operations/x').map(call => call.headers['idempotency-key']);
  assert.equal(keys[0], keys[1]);
});

test('unserializable inputs never change a POST to a GET', async () => {
  const client = connect();
  for (const input of [() => {}, Symbol(), { toJSON: () => undefined }, 1n]) {
    await assert.rejects(client.run('x', input), fails('invalid'));
  }
  assert.equal(fake.calls.length, 0);
});

test('job reads reject malformed data and results from a different job', async () => {
  const client = connect();
  for (const json of [{ id: ada, state: 'running' }, { id: ada, version: 1 }, { id: crypto.randomUUID(), state: 'succeeded', version: 1 }]) {
    fake.onRead = () => ({ json });
    await assert.rejects(client.job(ada).state(), fails('failed'));
  }
  fake.onRead = () => ({ json: { items: [{}] } });
  await assert.rejects(client.jobs(), fails('failed'));
});

test('a lost call is not sent again when the computer wakes days later', async t => {
  const real = Date.now;
  t.after(() => (Date.now = real));
  fake.operations['x'] = () => {
    Date.now = () => real() + 3 * 86_400_000;
    return fake.calls.length === 1 ? { drop: true } : { json: 1 };
  };
  await assert.rejects(connect({ clientId: undefined }).run('x'), fails('network'));
  assert.equal(fake.calls.length, 1);
});

test('a tab suspended during sign-in cannot dispatch a stale call', async t => {
  const real = Date.now;
  t.after(() => (Date.now = real));
  fake.tokenAnswer = () => {
    Date.now = () => real() + 3 * 86_400_000;
    return undefined;
  };
  fake.operations['x'] = () => ({ json: 1 });
  await assert.rejects(connect().run('x'), fails('network'));
  assert.equal(fake.calls.length, 0);
});

test('a retry due after the in-progress deadline preserves the last answer', async () => {
  times.retry = 100;
  times.inProgress = 50;
  fake.operations['x'] = answers(problem(409, 'in_progress'), { json: 1 });
  await assert.rejects(connect().run('x'), fails('in_progress', { status: 409 }));
  assert.equal(fake.calls.length, 1);
});

test('an answer that finishes reading after a session change is discarded', async () => {
  const transport = new Transport(fake.apiUrl, undefined, undefined);
  fake.operations['x'] = () => ({ json: 1 });
  const result = transport.call({ path: '/v1/customers/operations/x', json: '{}' }, {}, async response => {
    const value = await response.text();
    transport.stop(new PortaqorError('other_user'));
    return value;
  });
  await assert.rejects(result, fails('other_user'));
});

test('the next call does not reuse a replacement token that the server also refused', async () => {
  const client = connect();
  fake.operations['x'] = () => problem(401, 'sign_in');
  await assert.rejects(client.run('x'), fails('sign_in'));
  assert.equal(fake.tokenRequests.length, 2);
  fake.operations['x'] = () => ({ json: 1 });
  assert.equal(await client.run('x'), 1);
  assert.equal(fake.tokenRequests.length, 3);
});

test('a malformed explicit key is refused before a browser can trim it and start unrecoverable work', async () => {
  const client = connect({ clientId: undefined });
  const key = newKey();
  for (const bad of [key + ' ', ' ' + key, key.slice(1), null as unknown as string]) {
    await assert.rejects(client.startJob('report', {}, { key: bad }), fails('invalid'));
  }
  const signedIn = connect();
  await assert.rejects(signedIn.run('x', {}, { key: key + ' ' }), fails('invalid'));
  await assert.rejects(signedIn.job(ada, key).sendInput('answer', {}, { key: key.slice(1) }), fails('invalid'));
  assert.equal(fake.calls.length, 0);
  const contactKey = crypto.randomUUID();
  await signedIn.startJob('report', {}, { key: contactKey });
  assert.equal(fake.calls[0]?.headers['idempotency-key'], contactKey);
});

for (const first of ['abort', 'refusal']) {
  test(`an interrupted write keeps its retry key alongside a refused duplicate (${first} first)`, async () => {
    const client = connect();
    const controller = new AbortController();
    const reason = new Error('left the page');
    fake.operations['x'] = async () => {
      if (fake.calls.length === 1) return { hang: true };
      if (fake.calls.length === 2) {
        if (first === 'abort') await until(() => controller.signal.aborted);
        return problem(403, 'denied');
      }
      return { json: 1 };
    };
    const interrupted = assert.rejects(client.run('x', {}, { signal: controller.signal }), reason);
    await until(() => fake.calls.length === 1);
    const refused = assert.rejects(client.run('x', {}, { timeout: 5 }), fails('denied'));
    if (first === 'refusal') await refused;
    else await until(() => fake.calls.length === 2);
    controller.abort(reason);
    await Promise.all([interrupted, refused]);
    assert.equal(await client.run('x'), 1);
    assert.equal(new Set(fake.calls.map(call => call.headers['idempotency-key'])).size, 1);
  });
}

test('a short timeout retries independently while an equal call succeeds and a job remains readable', async () => {
  const client = connect();
  const job = await client.startJob('report');
  const calls = () => fake.callsTo('operations/x');
  fake.operations['x'] = answers({ hang: true }, { json: 1 });
  const slow = client.run('x', {}, { timeout: 3, attemptTimeout: 0.25 });
  await until(() => calls().length === 1);
  const [other, state] = await Promise.all([client.run('x', {}, { timeout: 5 }), job.state()]);
  assert.equal(other, 1);
  assert.equal(state.id, job.id);
  assert.equal(await slow, 1);
  assert.equal(calls().length, 3);
  assert.equal(new Set(calls().map(call => call.headers['idempotency-key'])).size, 1);
});

test('an outcome_unknown answer to an automatic retry settles the key for the next intended change', async () => {
  const client = connect();
  fake.operations['x'] = answers({ drop: true }, problem(409, 'outcome_unknown'), { json: 1 });
  await assert.rejects(client.run('x'), fails('outcome_unknown'));
  assert.equal(await client.run('x'), 1);
  const keys = fake.calls.map(call => call.headers['idempotency-key']);
  assert.equal(keys[0], keys[1]);
  assert.notEqual(keys[1], keys[2]);
});

test('an upload shows that it runs until it has succeeded, failed or been aborted', async () => {
  const client = connect();
  const file = new Blob(['hello']);
  const values: [number, number][] = [];
  let during: boolean | undefined;
  fake.operations['upload'] = () => { during = client.uploading; return { json: 1 }; };
  assert.equal(client.uploading, false);
  await client.run('upload', {}, { file, onUploadProgress: (sent, total) => values.push([sent, total]) });
  assert.deepEqual([during, client.uploading], [true, false]);
  // Without the API of a browser only the end is known.
  assert.deepEqual(values, [[5, 5]]);

  fake.operations['upload'] = () => problem(413, 'too_large');
  await assert.rejects(client.run('upload', {}, { file }), fails('too_large'));
  assert.equal(client.uploading, false);

  fake.operations['upload'] = () => ({ hang: true });
  const controller = new AbortController();
  const aborted = assert.rejects(client.run('upload', {}, { file, signal: controller.signal }));
  assert.equal(client.uploading, true);
  controller.abort();
  await aborted;
  assert.equal(client.uploading, false);

  // A call without a file is no upload, and a job with one is.
  fake.operations['x'] = () => { during = client.uploading; return { json: 1 }; };
  await client.run('x');
  assert.equal(during, false);
  fake.onStart = () => { during = client.uploading; return { status: 202, json: { id: ada } }; };
  await client.startJob('case.import', {}, { file });
  assert.equal(during, true);
});

test('a 300 ms deadline bounds a hung operation and leaves its key available for recovery', async () => {
  fake.operations['order.hang'] = () => ({ hang: true });
  const client = connect();
  const started = performance.now();
  await assert.rejects(client.run('order.hang', {}, { timeout: 0.3 }), fails('network', { outcome: 'unknown' }));
  assert.ok(performance.now() - started < 500);
  assert.equal(fake.calls.length, 1);
  fake.operations['order.hang'] = () => ({ json: 1 });
  assert.equal(await client.run('order.hang', {}), 1);
  assert.equal(new Set(fake.calls.map(call => call.headers['idempotency-key'])).size, 1);
});

test('one early warning and one total deadline cover the default call', async () => {
  assert.equal(times.call, 60_000);
  assert.equal(times.slow, 5000);
  times.call = 140;
  times.slow = 20;
  fake.operations['x'] = () => ({ hang: true });
  const events: string[] = [];
  const client = connect({ onSlow: () => { events.push('slow'); } });
  await assert.rejects(client.run('x'), fails('network'));
  events.push('ended');
  await wait(35);
  assert.deepEqual(events, ['slow', 'ended']);
  assert.equal(fake.calls.length, 1);
});

test('the total limit applies during sign-in, even before a job can be sent', async () => {
  const client = connect({ tokenProvider: () => new Promise(() => {}), timeout: 0.1 });
  await assert.rejects(client.startJob('report', {}, { remember: 'slot' }), fails('network', { outcome: 'not_done' }));
  assert.equal(fake.calls.length, 0);
});

test('a server pause cannot extend the deadline or cause a second send', async () => {
  fake.operations['x'] = answers(problem(503, 'unavailable', {}, { 'Retry-After': '1' }), { json: 1 });
  await assert.rejects(connect().run('x', {}, { timeout: 0.1 }), fails('unavailable', { outcome: 'not_done', retryAfter: 1 }));
  assert.equal(fake.calls.length, 1);
});

test('a slow warning survives attempt retries, and callback errors do not end the call', async () => {
  fake.operations['x'] = answers({ hang: true }, { hang: true }, { json: 7 });
  const client = connect({ timeout: 3, attemptTimeout: 0.1, slowAfter: 0.02, onSlow: () => assert.fail() });
  const error = new Error('render failed');
  assert.equal(await client.run('x', {}, { onSlow: async () => { throw error; } }), 7);
  assert.deepEqual(reported, [error]);
  assert.equal(fake.calls.length, 3);
});

test('settling, cancelling or declining the warning cannot leave a delayed callback', async () => {
  fake.operations['x'] = answers({ json: 1 }, { hang: true }, { hang: true });
  let calls = 0;
  const client = connect({ onSlow: () => { calls++; }, slowAfter: 0.15 });
  assert.equal(await client.run('x'), 1);
  const controller = new AbortController();
  const cancelled = assert.rejects(client.run('x', {}, { signal: controller.signal }), { name: 'AbortError' });
  await until(() => fake.calls.length === 2);
  controller.abort();
  await cancelled;
  await assert.rejects(client.run('x', {}, { onSlow: false, timeout: 0.2 }), fails('network'));
  assert.equal(calls, 0);
});

test('a timeout after a job start is recoverable and an upload releases its indicator', async () => {
  fake.onStart = () => ({ hang: true });
  const client = connect();
  const job = client.startJob('report', {}, { timeout: 0.15, remember: 'slot', file: new Blob(['a']) });
  assert.equal(client.uploading, true);
  await assert.rejects(job, fails('network', { outcome: 'unknown' }));
  assert.equal(fake.calls.length, 1);
  assert.equal(client.uploading, false);
  fake.onLookup = () => ({ json: { id: ada } });
  assert.equal((await client.resumeJob('slot'))?.id, ada);
});

test('explicit deadlines include stalled file bodies even when the reader ignores cancellation', async t => {
  t.mock.method(globalThis, 'fetch', async () => new Response(new ReadableStream(), {
    headers: { 'Content-Disposition': 'attachment; filename="a.txt"' },
  }));
  const client = connect({ clientId: undefined });
  await assert.rejects(client.download('x', {}, { timeout: 0.1, signal: AbortSignal.timeout(1500) }), fails('network'));
});

test('invalid timer options fail before accepting a request', async () => {
  const client = connect();
  for (const options of [{ timeout: 0 }, { timeout: Infinity }, { slowAfter: NaN }, { attemptTimeout: -1 },
    { onSlow: true as never }, { attemptTimeout: 3_000_000 }]) {
    assert.throws(() => connect(options), fails('invalid'));
    await assert.rejects(client.run('x', {}, options), fails('invalid'));
  }
  assert.equal(fake.calls.length + fake.tokenRequests.length, 0);
});

test('a late successful body cannot bypass the deadline while the page clock is suspended', async t => {
  const clock = Date.now;
  fake.operations['x'] = () => {
    t.mock.method(Date, 'now', () => clock() + 10_000);
    return { json: 1 };
  };
  await assert.rejects(connect({ clientId: undefined }).run('x', {}, { timeout: 1 }), fails('network', { outcome: 'unknown' }));
  assert.equal(fake.calls.length, 1);
});

test('a broken download cannot remove the default deadline for the next attempt', async t => {
  times.call = 160;
  let requests = 0;
  t.mock.method(globalThis, 'fetch', async () => {
    if (++requests > 1) return new Promise<Response>(() => {});
    const body = new ReadableStream({ start(controller) { controller.error(new Error('interrupted')); } });
    return new Response(body, { headers: { 'Content-Disposition': 'attachment; filename="a.txt"' } });
  });
  const client = connect({ clientId: undefined });
  await assert.rejects(client.download('x', {}, { signal: AbortSignal.timeout(600) }), fails('network'));
  assert.equal(requests, 2);
});

test('a successful download can finish beyond the default deadline', async t => {
  times.call = 80;
  t.mock.method(globalThis, 'fetch', async () => {
    const body = new ReadableStream({ start(controller) { setTimeout(() => controller.close(), 140); } });
    return new Response(body, { headers: { 'Content-Disposition': 'attachment; filename="a.txt"' } });
  });
  const file = await connect({ clientId: undefined }).download('x');
  assert.equal(file.name, 'a.txt');
});

test('a long interior run of slashes is preserved when trimming the API prefix', async t => {
  const prefix = fake.apiUrl + '/'.repeat(40_000) + 'app';
  let sent = '';
  t.mock.method(globalThis, 'fetch', async (url: string) => {
    sent = url;
    return Response.json(1);
  });
  const start = performance.now();
  const client = connect({ url: prefix + '///?ignored=1#fragment', clientId: undefined });
  assert.ok(performance.now() - start < 300);
  assert.equal(await client.run('read'), 1);
  assert.equal(sent, prefix + '/v1/customers/operations/read');
});

test('checking retained keys samples both clocks once per sweep and expires keys after sleep', async t => {
  const keys: string[] = [];
  t.mock.method(globalThis, 'fetch', (_url: string, init: RequestInit) => {
    keys.push(new Headers(init.headers).get('idempotency-key')!);
    throw new Error('dropped');
  });
  const client = connect({ clientId: undefined, retry: false });
  for (let i = 0; i < 100; i++) await assert.rejects(client.run('save', i), fails('network'));
  const clock = Date.now;
  const wall = t.mock.method(Date, 'now', () => clock());
  const steady = t.mock.method(performance, 'now');
  await assert.rejects(client.run('save', 0), fails('network'));
  assert.equal(keys.at(-1), keys[0]);
  assert.ok(wall.mock.callCount() < 10 && steady.mock.callCount() < 10, 'clock reads are independent of how many keys are retained');
  wall.mock.mockImplementation(() => clock() + times.keepKey + 1);
  await assert.rejects(client.run('save', 0), fails('network'));
  assert.notEqual(keys.at(-1), keys[0]);
});

test('one cancellation signal covers the whole request even when a view owns the call', async t => {
  const untilClosed = new AbortController();
  const client = connect({ clientId: undefined });
  t.mock.method(globalThis, 'fetch', () => Promise.resolve(Response.json(1)));
  const combined = t.mock.method(AbortSignal, 'any');
  assert.equal(await client.run('read', {}, { signal: untilClosed.signal }), 1);
  assert.equal(combined.mock.callCount(), 1);
});
