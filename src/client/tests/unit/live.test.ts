import assert from 'node:assert/strict';
import { test } from 'node:test';
import { PortaqorError } from '../../src/errors.ts';
import type { Client, FollowHandlers, JobState, Topics } from '../../src/index.ts';
import { Pace, pause } from '../../src/pace.ts';
import { times } from '../../src/time.ts';
import { ada, bram, fakePortaqor, problem } from '../../testing/index.ts';
import { connect, fake, input, page, reported, setup, show, signIn, until, wait } from './page.ts';

setup();

const job = '0190a000-0000-7000-8000-000000000001';
const scopes = [{ name: 'case', key: ada }];
const other = [{ name: 'case', key: bram }];

/** Follows and writes everything that the page is told into one list. */
function record(client: Client, topics: Topics = { scopes }, more: FollowHandlers = {}) {
  const log: string[] = [];
  const subscription = client.follow(topics, {
    onReady: () => log.push('ready'),
    onReset: () => log.push('reset'),
    onJob: state => log.push(`job ${state.state} ${state.version}`),
    onChanged: change => log.push(`changed ${change.scope} ${change.key}`),
    onState: change => log.push(`state ${change.name} ${change.scope} ${change.key}`),
    onMessage: message => log.push(`message ${JSON.stringify(message)}`),
    onMode: mode => log.push(mode),
    onRefused: topics => log.push(`refused ${JSON.stringify(topics)}`),
    onEnd: error => log.push(`end ${error.code}`),
    ...more,
  });
  return { log, close: () => subscription.close() };
}

test('a page is told when to read, and then gets every kind of event', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  const stream = fake.lastStream;
  assert.equal(stream.call.headers['accept'], 'text/event-stream');
  assert.deepEqual(stream.call.json, { jobs: [], scopes, after: null });
  assert.match(stream.call.headers['authorization'] ?? '', /^Bearer /);

  stream.raw(': alive\n\n');
  stream.send('changed', { scope: 'case', key: ada }, '2');
  stream.send('state', { name: 'presence', scope: 'case', key: ada }, '3');
  stream.send('message', { type: 'case.commented', scope: 'case', key: ada, data: { by: 'Zoë' } }, '4');
  stream.send('message', { type: 'contact.greeting', data: {} }, '5');
  stream.send('changed', { scope: 'case', key: bram }, '6');
  stream.send('of.the.future', { a: 1 }, '7');
  stream.raw('event: changed\ndata: { broken\n\n');
  stream.send('changed', { scope: 'case', key: ada }, '8');
  await until(() => log.length >= 7);
  assert.deepEqual(log, [
    'live',
    'ready',
    `changed case ${ada}`,
    `state presence case ${ada}`,
    `message {"type":"case.commented","scope":"case","key":"${ada}","data":{"by":"Zoë"}}`,
    'message {"type":"contact.greeting","data":{}}',
    `changed case ${ada}`,
  ]);
});

test('a signed-in page can follow messages alone, even after another topic is refused', async () => {
  const client = connect();
  assert.throws(() => client.follow({}, {}), { code: 'invalid' });
  assert.throws(() => connect({ clientId: undefined }).follow({ messages: true }, {}), { code: 'invalid' });
  const { log, close } = record(client, { messages: true });
  await until(() => log.includes('ready'));
  assert.deepEqual(fake.lastStream.call.json, { jobs: [], scopes: [], after: null });
  fake.lastStream.send('message', { type: 'maintenance', data: { minutes: 5 } }, '7');
  await until(() => log.length >= 3);
  assert.equal(log.at(-1), 'message {"type":"maintenance","data":{"minutes":5}}');
  fake.onStream = stream => stream.send('ready', { refused: [0] }, '8');
  const mixed = record(client, { scopes, messages: true });
  await until(() => mixed.log.includes('ready'));
  assert.ok(mixed.log.includes(`refused ${JSON.stringify(scopes)}`));
  assert.equal(fake.lastStream.call.json.after, '7');
  close();
  fake.lastStream.send('message', { type: 'maintenance', data: { minutes: 3 } }, '9');
  await until(() => mixed.log.at(-1) === 'message {"type":"maintenance","data":{"minutes":3}}');
  mixed.close();
  await until(() => fake.lastStream.closed);
});

test('closing the last subscription and immediately following again starts without a cursor', async () => {
  const client = connect();
  const first = record(client, { messages: true });
  await until(() => first.log.includes('ready'));
  first.close();
  const next = record(client, { messages: true });
  await until(() => next.log.includes('ready'));
  assert.equal(fake.streams.length, 2);
  assert.equal(fake.lastStream.call.json.after, null);
  fake.lastStream.send('message', { type: 'maintenance', data: {} }, '2');
  await until(() => next.log.at(-1) === 'message {"type":"maintenance","data":{}}');
  assert.deepEqual(first.log, ['live', 'ready']);
});

test('a replacement subscription gets neither the remaining notices nor the cursor of the previous poll', async () => {
  times.ready = 60;
  times.poll = 20;
  fake.onStream = stream => stream.raw(': padding\n\n');
  const cursors: unknown[] = [];
  fake.onPoll = call => {
    cursors.push(call.json.after);
    const events = cursors.length === 2 ? [2, 3].map(minutes => ({
      id: String(minutes), event: 'message', data: { type: 'maintenance', data: { minutes } },
    })) : [];
    return { json: { events, position: cursors.length === 1 ? '1' : '3', reset: null, refused: [] } };
  };
  const client = connect();
  let next: ReturnType<typeof record> | undefined;
  const first = record(client, { messages: true }, {
    onMessage: () => {
      first.close();
      next = record(client, { messages: true });
    },
  });
  await until(() => cursors.length >= 3 && next?.log.includes('ready'));
  assert.deepEqual(next?.log.filter(line => line.startsWith('message')), []);
  assert.deepEqual(cursors.slice(0, 3), [null, '1', null]);
});

test('a second refusal from the old stream does not cancel a replacement subscription', async () => {
  fake.onStream = stream => stream.send('ready', { refused: fake.streams.length === 1 ? [0, 1] : [] }, '1');
  const client = connect();
  let next: ReturnType<typeof record> | undefined;
  const first = record(client, { scopes: [...scopes, ...other] }, {
    onRefused: () => {
      first.close();
      next = record(client, { scopes: other });
    },
  });
  await until(() => next?.log.some(line => line === 'ready' || line.startsWith('refused')));
  assert.deepEqual(next?.log, ['live', 'ready']);
  assert.equal(fake.streams.length, 2);
  assert.deepEqual(fake.lastStream.call.json, { jobs: [], scopes: other, after: null });
});

test('a refusal stops a pending job read and its retries while messages continue', async () => {
  let answer!: (response: ReturnType<typeof problem>) => void;
  const pending = new Promise<ReturnType<typeof problem>>(resolve => { answer = resolve; });
  let reads = 0;
  fake.onRead = () => {
    reads++;
    return pending;
  };
  const { log } = record(connect(), { jobs: [job], messages: true });
  await until(() => reads === 1);
  fake.onStream = stream => stream.send('ready', { refused: [0] }, '2');
  fake.lastStream.end('permission');
  await until(() => log.some(line => line.startsWith('refused')));
  answer(problem(503, 'unavailable', {}, { 'Retry-After': '0' }));
  fake.lastStream.send('message', { type: 'maintenance', data: {} }, '3');
  await until(() => log.at(-1) === 'message {"type":"maintenance","data":{}}');
  await wait(100);
  assert.equal(reads, 1);
});

test('characters cut in the middle and other line breaks arrive whole', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  const text = `event: message\r\nid: 9\r\ndata: {"type":"a",\r\ndata: "data":"Zoë 😀"}\r\n\r\n`;
  for (const byte of new TextEncoder().encode(text)) {
    fake.lastStream.raw(Uint8Array.of(byte));
    await wait(0);
  }
  await until(() => log.length === 3);
  assert.equal(log[2], 'message {"type":"a","data":"Zoë 😀"}');
  fake.lastStream.end('time');
  await until(() => fake.streams.length === 2);
  assert.equal(fake.lastStream.call.json.after, '9');
});

test('a reopened stream continues after the last position without a new read', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  for (const [index, end] of (['time', 'restart', 'permission', undefined, 'drop'] as const).entries()) {
    fake.lastStream.send('changed', { scope: 'case', key: ada }, `p${index}`);
    await until(() => log.filter(line => line.startsWith('changed')).length === index + 1);
    if (end === 'drop') {
      fake.lastStream.drop();
    } else {
      fake.lastStream.end(end);
    }
    await until(() => fake.streams.length === index + 2);
    assert.equal(fake.lastStream.call.json.after, `p${index}`);
  }
  assert.equal(log.filter(line => line === 'ready').length, 1);
  assert.equal(log.includes('reset'), false);
});

test('without a position a reopened stream makes the page read again', async () => {
  fake.onStream = stream => stream.send('ready', { refused: [] });
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  fake.lastStream.drop();
  await until(() => log.filter(line => line === 'ready').length === 2);
});

test('a position that is too old, before and after ready', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  fake.onStream = stream => {
    stream.send('reset', { reason: 'position' });
    setTimeout(() => {
      assert.equal(log.includes('reset'), false, 'changes until ready would be missed');
      stream.send('ready', { refused: [] }, '50');
    }, 30);
  };
  fake.lastStream.drop();
  await until(() => log.includes('reset'));
  assert.equal(log.filter(line => line === 'ready').length, 1);
  fake.lastStream.send('reset', { reason: 'position' }, '60');
  await until(() => log.filter(line => line === 'reset').length === 2);
  fake.onStream = stream => stream.send('ready', { refused: [] }, '61');
  fake.lastStream.drop();
  await until(() => fake.streams.length === 3);
  assert.equal(fake.lastStream.call.json.after, '60');
});

test('while the server is behind, the page reads again and again until ready', async () => {
  times.poll = 20;
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  fake.lastStream.send('reset', { reason: 'delayed' });
  await until(() => log.filter(line => line === 'reset').length >= 4);
  fake.lastStream.send('ready', { refused: [] }, '2');
  fake.lastStream.send('ready', { refused: [] }, '3');
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '4');
  await until(() => log.at(-1) === `changed case ${ada}`);
  const resets = log.length;
  await wait(100);
  assert.equal(log.length, resets);
  assert.deepEqual(log.slice(-3), ['reset', 'ready', `changed case ${ada}`]);
  assert.equal(log.filter(line => line === 'ready').length, 2);
});

test('a checkpoint moves the position without asking for another read, even after a delayed stream closes', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  fake.lastStream.send('ready', { refused: [] }, '2');
  fake.lastStream.send('reset', { reason: 'delayed' });
  await until(() => log.includes('reset'));
  fake.lastStream.drop();
  await until(() => fake.streams.length === 2);
  assert.equal(fake.lastStream.call.json.after, '2');
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '3');
  await until(() => log.at(-1) === `changed case ${ada}`);
  assert.equal(log.filter(line => line === 'ready').length, 1);
});

test('all subscriptions of a page share one stream, and a new topic joins with the position', async () => {
  const client = connect();
  const first = record(client);
  const second = record(client);
  await until(() => first.log.includes('ready') && second.log.includes('ready'));
  await wait(30);
  assert.equal(fake.streams.length, 1);

  const known = record(client);
  await until(() => known.log.includes('ready'));
  assert.equal(fake.streams.length, 1, 'the open stream carries this topic already');
  assert.equal(known.log[0], 'live');

  fake.lastStream.send('changed', { scope: 'case', key: ada }, '7');
  await until(() => known.log.length === 3);
  const third = record(client, { scopes: other });
  await until(() => third.log.includes('ready'));
  assert.equal(fake.streams.length, 2);
  assert.deepEqual(fake.lastStream.call.json, { jobs: [], scopes: [...scopes, ...other], after: '7' });
  await until(() => fake.streams[0]?.closed);
  assert.equal(first.log.filter(line => line === 'ready').length, 1);

  first.close();
  second.close();
  known.close();
  await until(() => fake.streams.length === 3);
  assert.deepEqual(fake.lastStream.call.json.scopes, other);
  assert.equal(fake.lastStream.closed, false);
  third.close();
  await until(() => fake.lastStream.closed);
  const again = record(client);
  await until(() => again.log.includes('ready'));
});

test('a job is read at the start, and older or repeated events are ignored', async () => {
  fake.jobs.set(job, { id: job, type: 'case.import', state: 'running', version: 5, percent: 10, data: { row: 1 } });
  const states: unknown[] = [];
  const { log } = record(connect(), { jobs: [job] }, { onJob: state => states.push(state) });
  await until(() => states.length === 1);
  assert.deepEqual(states[0], fake.jobs.get(job));
  assert.ok(log.includes('ready'));
  const stream = fake.lastStream;
  stream.send('job', { id: job, state: 'running', version: 4, percent: 5 }, '2');
  stream.send('job', { id: job, state: 'running', version: 5, percent: 10 }, '3');
  stream.send('job', { id: job, state: 'running', version: 7, percent: 70, step: '<b>rows</b>' }, '4');
  stream.send('job', { id: job, state: 'running', version: 6, percent: 60 }, '5');
  stream.send('job', { id: job, state: 'running' }, '6');
  await until(() => states.length === 2);
  await wait(30);
  assert.deepEqual(states[1], { type: 'case.import', id: job, state: 'running', version: 7, percent: 70, step: '<b>rows</b>' });
  assert.equal(states.length, 2);
});

test('progress data comes with the event, and never from an older one', async () => {
  fake.jobs.set(job, { id: job, type: 'case.import', state: 'running', version: 1, data: { row: 0 } });
  const states: Record<string, unknown>[] = [];
  const onJob = (state: object) => states.push({ ...state });
  // Two parts of the page. What one does with its data is not seen by the other.
  const client = connect();
  record(client, { jobs: [job] }, { onJob: state => { onJob(state); if (state.data) (state.data as { row: number }).row = -1; } });
  const other: unknown[] = [];
  record(client, { jobs: [job] }, { onJob: state => other.push(state.data ?? state.dataOmitted) });
  await until(() => states.length === 1 && other.length === 1);
  const reads = () => fake.callsTo(`jobs/${job}`).length;
  const before = reads();
  const event = { id: job, state: 'running' };
  const shown = { ...event, type: 'case.import' };
  fake.lastStream.send('job', { ...event, version: 2, percent: 10, data: { row: 1 } }, '2');
  fake.lastStream.send('job', { ...event, version: 3, percent: 20, dataOmitted: true }, '3');
  fake.lastStream.send('job', { ...event, version: 4, data: { row: 3 } }, '4');
  fake.lastStream.send('job', { ...event, version: 5 }, '5');
  await until(() => states.length === 5 && other.length === 5);
  assert.deepEqual(states.slice(1).map(({ version, percent, data, dataOmitted }) => [version, percent, dataOmitted, data === undefined]), [
    [2, 10, undefined, false], [3, 20, true, true], [4, undefined, undefined, false], [5, undefined, undefined, true],
  ]);
  assert.deepEqual(states[4], { ...shown, version: 5 });
  assert.deepEqual(other.slice(1), [{ row: 1 }, true, { row: 3 }, undefined]);
  assert.equal(reads(), before, 'an event with its data needs no other request');
});

test('a page that polls gets the same progress data', async () => {
  times.poll = 20;
  fake.onOpen = call => (call.headers['accept'] === 'application/json; presence=1' ? undefined : problem(429, 'limited', {}, { 'Retry-After': '0' })) as never;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  let events: unknown[] = [];
  fake.onPoll = () => {
    const answer = { events, position: '9', reset: null, refused: [] };
    events = [];
    return { json: answer };
  };
  const states: unknown[] = [];
  record(connect(), { jobs: [job] }, { onJob: state => states.push(state) });
  await until(() => states.length === 1);
  events = [
    { id: '2', event: 'job', data: { id: job, state: 'running', version: 2, data: { row: 1 } } },
    { id: '3', event: 'job', data: { id: job, state: 'running', version: 3, dataOmitted: true } },
    { id: '4', event: 'job', data: { id: job, state: 'running', version: 4 } },
  ];
  await until(() => states.length === 4);
  assert.deepEqual(states.slice(1), [
    { id: job, state: 'running', version: 2, data: { row: 1 } },
    { id: job, state: 'running', version: 3, dataOmitted: true },
    { id: job, state: 'running', version: 4 },
  ]);
});

test('a job can be followed to its end with one call', async () => {
  const client = connect();
  const started = await client.startJob<{ rows: number }>('case.import');
  const seen: string[] = [];
  const finished = started.finished(state => seen.push(`${state.state} ${state.waitingFor ?? ''}`));
  await until(() => seen.length === 1);
  fake.jobs.set(started.id, { id: started.id, type: 'case.import', state: 'waiting', version: 2, waitingFor: 'approval' });
  fake.lastStream.send('job', { id: started.id, state: 'waiting', version: 2 }, '2');
  await until(() => seen.length === 2);
  fake.jobs.set(started.id, { id: started.id, type: 'case.import', state: 'succeeded', version: 4, result: { rows: 3 } });
  fake.lastStream.send('job', { id: started.id, state: 'running', version: 3 }, '3');
  fake.lastStream.send('job', { id: started.id, state: 'succeeded', version: 4 }, '4');
  assert.deepEqual((await finished).result, { rows: 3 });
  assert.deepEqual(seen, ['queued ', 'waiting approval', 'running ', 'succeeded ']);
  await until(() => fake.lastStream.closed);
});

test('a page always knows whether its user may cancel a job', async () => {
  const client = connect();
  const { id } = await client.startJob('case.import');
  const seen: string[] = [];
  const read = () => fake.callsTo(`jobs/${id}`).length;
  fake.jobs.set(id, { id, type: 'case.import', state: 'running', version: 1, can: { cancel: true } });
  const subscription = client.follow({ jobs: [id] }, { onJob: state => seen.push(`${state.state} ${state.can?.cancel}`) });
  await until(() => seen.length === 1);
  // An event is the same for everybody, so it says only when nobody can cancel any more.
  fake.lastStream.send('job', { id, state: 'running', version: 2 }, '2');
  await until(() => seen.length === 2);
  fake.lastStream.send('job', { id, state: 'running', version: 3, can: { cancel: false } }, '3');
  await until(() => seen.length === 3);
  fake.jobs.set(id, { id, type: 'case.import', state: 'failed', version: 5, can: { cancel: false } });
  fake.lastStream.send('job', { id, state: 'failed', version: 5, can: { cancel: false } }, '4');
  await until(() => seen.length === 4);
  // Staff start it again: only a read knows the right of this user.
  const before = read();
  fake.jobs.set(id, { id, type: 'case.import', state: 'queued', version: 6, can: { cancel: true } });
  fake.lastStream.send('job', { id, state: 'queued', version: 6 }, '5');
  await until(() => seen.length === 5);
  assert.deepEqual(seen, ['running true', 'running true', 'running false', 'failed false', 'queued true']);
  assert.equal(read(), before + 1);
  subscription.close();
});

test('a visitor receives broadcasts on the stream that follows a job to its end', async () => {
  const visitor = connect({ clientId: undefined });
  const started = await visitor.startJob('case.report');
  const messages: string[] = [];
  const finished = started.finished(undefined, { onMessage: message => messages.push(message.type) });
  await until(() => fake.streams.length === 1);
  fake.lastStream.send('message', { type: 'maintenance', data: {} }, '2');
  await until(() => messages.length > 0);
  fake.jobs.set(started.id, { id: started.id, state: 'succeeded', version: 2 });
  fake.lastStream.send('job', { id: started.id, state: 'succeeded', version: 2 }, '3');
  assert.equal((await finished).state, 'succeeded');
  assert.deepEqual(messages, ['maintenance']);
  assert.equal(fake.streams.length, 1);
  await until(() => fake.lastStream.closed);
});

test('following a job to its end fails with a refusal, an abort or a closed client', async () => {
  const client = connect();
  await assert.rejects(client.job(job).finished(), { code: 'denied' });
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const reason = new Error('Dialog closed');
  await assert.rejects(client.job(job).finished(undefined, { signal: AbortSignal.abort(reason) }), reason);
  const controller = new AbortController();
  const aborted = assert.rejects(client.job(job).finished(undefined, { signal: controller.signal }), reason);
  controller.abort(reason);
  await aborted;
  const closed = assert.rejects(client.job(job).finished(), { code: 'closed' });
  await wait(20);
  client.close();
  await closed;
});

test('the final state of a job is read until it arrives', async () => {
  times.poll = 20;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  const { get } = fake.jobs;
  let failures = 0;
  fake.jobs.get = id => {
    if (failures++ < 5) {
      throw new Error('Database is away');
    }
    return get.call(fake.jobs, id);
  };
  fake.jobs.set(job, { id: job, state: 'failed', version: 2 });
  fake.lastStream.send('job', { id: job, state: 'failed', version: 2 }, '2');
  await until(() => log.includes('job failed 2'));
});

test('a read of a job that meets the limit for calls waits as long as the server says', async () => {
  times.poll = 20;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const reads: number[] = [];
  fake.onRead = () => (reads.push(performance.now()) === 1 ? problem(429, 'limited', {}, { 'Retry-After': '1' }) : (undefined as never));
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  assert.equal(reads.length, 2);
  assert.ok(reads[1]! - reads[0]! >= 990, 'many jobs that are read again at once would stay over the limit');
});

test('a follower that comes while a stream is opening gets a stream that carries its topics', async () => {
  times.gather = 200;
  const later = '0190a000-0000-7000-8000-000000000002';
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  fake.jobs.set(later, { id: later, state: 'waiting', version: 1 });
  let answering = false;
  fake.onStream = stream => {
    if (answering) stream.send('ready', { refused: [] }, '1');
  };
  const client = connect();
  record(client, { jobs: [job] });
  await until(() => fake.streams.length === 1);
  const second = record(client, { jobs: [later] });
  answering = true;
  fake.lastStream.send('ready', { refused: [] }, '1');
  await until(() => fake.streams.length === 2);
  assert.deepEqual(fake.lastStream.call.json.jobs, [job, later]);
  await until(() => second.log.includes('job waiting 1'));
  fake.jobs.set(later, { id: later, state: 'succeeded', version: 2 });
  fake.lastStream.send('job', { id: later, state: 'succeeded', version: 2 }, '2');
  await until(() => second.log.includes('job succeeded 2'));
});

test('refused topics are reported once and not asked for again', async () => {
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  fake.onStream = stream => {
    const refused = stream.call.json.scopes.length === 2 ? [1, 99, 'x'] : [];
    stream.send('ready', { refused }, '1');
  };
  const client = connect();
  const { log } = record(client, { jobs: [job], scopes: [...scopes, ...other] });
  await until(() => log.includes('ready'));
  assert.deepEqual(log.filter(line => line.startsWith('refused')), [`refused [{"name":"case","key":"${ada}"}]`]);
  fake.lastStream.end('permission');
  await until(() => fake.streams.length === 2);
  assert.deepEqual(fake.lastStream.call.json.scopes, other);

  fake.onStream = stream => stream.send('ready', { refused: [0] }, '1');
  const visitor = connect();
  const all = record(visitor);
  await until(() => all.log.some(line => line.startsWith('refused')));
  await until(() => fake.lastStream.closed);
  assert.equal(all.log.includes('ready'), false);
});

test('a frozen server: reconnect first, questions after the second silence, and a stream again later', async () => {
  // A busy runner can pause longer than a local request. Only the first two streams simulate silence.
  times.silence = 600;
  times.poll = 20;
  times.streamAgain = 1200;
  let events: unknown[] = [];
  fake.onPoll = () => {
    times.silence = 2000;
    const answer = { events, position: '9', reset: null, refused: [] };
    events = [];
    return { json: answer };
  };
  const { log } = record(connect());
  await until(() => fake.streams.length === 2);
  assert.ok(fake.streams[0]?.closed);
  await until(() => log.includes('polling'));
  assert.equal(fake.streams.length, 2);
  events = [{ id: '8', event: 'changed', data: { scope: 'case', key: ada } }];
  await until(() => log.includes(`changed case ${ada}`));
  // The change can be in the first answer already. The next question then has its position.
  await until(() => fake.callsTo('events').findLast(call => call.headers['accept'] === 'application/json; presence=1')?.json.after === '9');
  await until(() => log.at(-1) === 'live');
  assert.equal(fake.streams.length, 3);
  assert.equal(fake.lastStream.call.json.after, '9');
  assert.equal(log.filter(line => line === 'polling').length, 1);
  assert.equal(log.filter(line => line === 'ready').length, 1);
});

test('a signal of life keeps a quiet stream open', async () => {
  // Far apart, because on a busy machine this process can stand still for half a second.
  times.silence = 2000;
  record(connect());
  await until(() => fake.streams.length === 1);
  for (let count = 0; count < 11; count++) {
    fake.lastStream.raw(': alive\n\n');
    await wait(250);
  }
  assert.equal(fake.streams.length, 1);
});

test('a proxy that holds the stream back: the page asks instead', async () => {
  times.ready = 60;
  times.poll = 20;
  // Headers and even signals get through, but no ready.
  fake.onStream = stream => stream.raw(': padding\n\n');
  let reset: string | null = null;
  fake.onPoll = () => ({ json: { events: [], position: '3', reset, refused: [] } });
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  assert.deepEqual(log, ['polling', 'ready']);
  assert.ok(fake.lastStream.closed);
  reset = 'delayed';
  await until(() => log.filter(line => line === 'reset').length >= 3);
});

test('too many streams of one user: the page asks instead', async () => {
  times.poll = 20;
  fake.onOpen = call => (call.headers['accept'] === 'application/json; presence=1' ? undefined : problem(429, 'limited', {}, { 'Retry-After': '0' })) as never;
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  assert.deepEqual(log, ['polling', 'ready']);
});

// Start with an open stream so 'connecting' tells us the client has received Retry-After.
async function pauseReconnect(status: number, seconds = 1) {
  const client = connect();
  const first = record(client);
  await until(() => first.log.includes('ready'));
  const attempts: number[] = [];
  fake.onOpen = () => {
    attempts.push(performance.now());
    if (attempts.length > 1) return undefined as never;
    return problem(status, status === 503 ? 'unavailable' : 'limited', {}, { 'Retry-After': String(seconds) });
  };
  const next = record(client, { scopes: other });
  await until(() => first.log.includes('connecting'));
  return { client, first, next, attempts };
}

for (const status of [503, 429]) {
  test(`Retry-After on ${status} survives a change of ${status === 503 ? 'visibility' : 'topics'}`, async () => {
    times.poll = 100;
    const { client, next, attempts } = await pauseReconnect(status);
    if (status === 503) {
      show('hidden');
      show('visible');
    } else {
      record(client, { messages: true });
    }
    await until(() => next.log.includes('ready'));
    assert.ok(attempts[1]! - attempts[0]! >= 990, 'the server asked for one second');
    const retry = fake.callsTo('events')[2]!;
    assert.equal(retry.headers['accept'], status === 503 ? 'text/event-stream' : 'application/json; presence=1');
    assert.deepEqual(retry.json, { jobs: [], scopes: [...scopes, ...other], after: '1' });
  });
}

test('replacing the last subscription keeps the pause but starts a fresh visit', async () => {
  const { client, first, next, attempts } = await pauseReconnect(503);
  first.close();
  next.close();
  await wait(20);
  const replacement = record(client, { messages: true });
  await until(() => replacement.log.includes('ready'));
  assert.ok(attempts[1]! - attempts[0]! >= 990);
  assert.equal(fake.lastStream.call.json.after, null);
  assert.equal(attempts.length, 2);
});

test('a server pause leaves other clients free and close stops the wait', async () => {
  const { client, first, next, attempts } = await pauseReconnect(503, 5);
  show('hidden');
  show('visible');
  const independent = record(connect(), { messages: true });
  await until(() => independent.log.includes('ready'));
  client.close();
  assert.equal(first.log.at(-1), 'end closed');
  assert.equal(next.log.at(-1), 'end closed');
  assert.equal(attempts.length, 2);
  assert.deepEqual(fake.lastStream.call.json, { jobs: [], scopes: [], after: null });
});

test('a late refusal from a canceled connection cannot pause its replacement', async () => {
  let reply = () => {};
  const held = new Promise<void>(resolve => (reply = resolve));
  fake.onOpen = async () => {
    fake.onOpen = undefined;
    await held;
    return problem(503, 'unavailable', {}, { 'Retry-After': '5' });
  };
  const client = connect();
  const first = record(client);
  await until(() => fake.callsTo('events').length === 1);
  first.close();
  const next = record(client, { scopes: other });
  reply();
  await until(() => next.log.includes('ready'));
  fake.lastStream.drop();
  await until(() => fake.streams.length === 2);
  assert.equal(fake.callsTo('events').length, 3);
  assert.deepEqual(first.log, []);
});

test('a server that is away for a moment is found again, one that refuses is not asked again', async () => {
  let opened = 0;
  fake.onOpen = () => {
    opened++;
    return (opened === 1 ? { drop: true } : opened === 2 ? problem(503, 'unavailable') : undefined) as never;
  };
  const client = connect();
  const { log } = record(client);
  await until(() => log.includes('ready'));
  assert.equal(opened, 3);

  fake.onOpen = () => problem(400, 'invalid');
  const { log: refused } = record(connect());
  await until(() => refused.length > 0);
  await wait(60);
  assert.deepEqual(refused, ['end invalid']);
});

test('200 pages do not come back in the same moment after a restart, and wait longer each time', () => {
  Object.assign(times, { reconnect: 5000, reconnectMost: 30_000 });
  for (const [lost, most] of [[0, 5000], [1, 5000], [2, 10_000], [3, 20_000], [4, 30_000], [40, 30_000]] as const) {
    const delays = Array.from({ length: 200 }, () => pause(lost));
    assert.ok(delays.every(delay => delay >= 0 && delay <= most));
    assert.equal(new Set(delays.map(delay => Math.floor((delay / most) * 10))).size, 10, 'spread over the whole time');
  }
});

test('a hidden tab closes its stream after a while and continues when it is shown', async () => {
  times.hidden = 60;
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  show('hidden');
  await wait(20);
  show('visible');
  await wait(80);
  assert.equal(fake.streams.length, 1, 'a short absence changes nothing');
  show('hidden');
  await until(() => log.at(-1) === 'paused');
  await until(() => fake.lastStream.closed);
  await wait(60);
  assert.equal(fake.streams.length, 1);
  show('visible');
  await until(() => log.at(-1) === 'reset');
  assert.deepEqual(log.slice(-2), ['live', 'reset']);
  assert.equal(fake.lastStream.call.json.after, '1');
  assert.equal(log.filter(line => line === 'ready').length, 1);
});

test('a hidden tab that others count on keeps its stream, and one that the browser suspends does not', async () => {
  times.hidden = 20;
  fake.onStream = stream => stream.send('ready', { refused: [], present: true }, '1');
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  show('hidden');
  await wait(60);
  assert.equal(fake.lastStream.closed, false);
  assert.equal(log.includes('paused'), false);

  // The server ends every stream after some minutes. The next one opens although nobody looks at the page.
  fake.lastStream.send('end', { reason: 'time' });
  fake.lastStream.end();
  await until(() => fake.streams.length === 2);
  fake.lastStream.send('changed', { scope: 'request', key: 'r1' }, '2');
  await wait(30);
  assert.equal(fake.lastStream.closed, false);

  page.dispatchEvent(new Event('freeze'));
  await until(() => fake.lastStream.closed);
  assert.equal(log.at(-1), 'paused');
  await wait(40);
  assert.equal(fake.streams.length, 2);
  page.dispatchEvent(new Event('resume'));
  show('visible');
  await until(() => log.at(-1) === 'reset');
  assert.equal(fake.streams.length, 3);
});

test('a hidden tab that polls asks less often and says that it is hidden', async t => {
  Object.assign(times, { ready: 20, poll: 10, hidden: 40 });
  const timers = t.mock.method(globalThis, 'setTimeout');
  fake.onStream = () => undefined;
  const hidden: number[] = [];
  fake.onPoll = call => {
    if (call.headers['accept'] === 'application/json; presence=2') hidden.push(performance.now());
    return { json: { events: [], position: '1', reset: null, refused: [], present: true } };
  };
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  show('hidden');
  // A slow response can fill the whole observation window. Check the time between actual polls.
  await until(() => hidden.length >= 5);
  assert.ok(hidden[4]! - hidden[0]! >= 120, 'at most four questions in 120 ms');
  assert.ok(fake.callsTo('events').slice(-5).every(call => call.headers['accept'] === 'application/json; presence=2'));
  // One timer when the tab hides and a full background interval after each of four replies.
  assert.ok(timers.mock.calls.filter(({ arguments: [, ms] }) => ms === times.hidden).length >= 5);
  assert.equal(log.includes('paused'), false);

  // The page follows nothing any more that others can see.
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [] } });
  await until(() => log.at(-1) === 'paused');
});

test('a hidden poll renews a short presence lease before the ordinary background timer', async () => {
  Object.assign(times, { ready: 20, poll: 10, hidden: 40, hiddenRenew: 50 });
  let renewals = 0;
  fake.onStream = () => undefined;
  fake.onPoll = call => {
    if (call.headers['accept']?.includes('presence=2')) {
      times.hidden = 10_000;
      renewals++;
    }
    return { json: { events: [], position: '1', reset: null, refused: [], present: true, shortLease: true } };
  };
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  show('hidden');
  await until(() => renewals >= 2);
  assert.equal(log.includes('paused'), false);
});

test('an error in one function of the page does not stop the others', async () => {
  const client = connect();
  const mistake = new Error('Mistake of the page');
  record(client, { scopes }, { onReady: () => { throw mistake; } });
  const { log } = record(client);
  await until(() => log.includes('ready'));
  assert.deepEqual(reported, [mistake]);
});

test('nothing is called after close, not even in the same moment', async () => {
  const client = connect();
  const second = { log: [] as string[], close: () => {} };
  record(client, { scopes }, { onChanged: () => second.close() });
  Object.assign(second, record(client));
  await until(() => second.log.includes('ready'));
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await wait(50);
  assert.equal(second.log.includes(`changed case ${ada}`), false);
});

test("a visitor follows only the own job, with its key and a connection of its own", async () => {
  const visitor = connect({ clientId: undefined });
  const [one, two] = [await visitor.startJob('case.report'), await visitor.startJob('case.report', { a: 1 })];
  const logs = [record(visitor, { jobs: [one] }), record(visitor, { jobs: [two] })];
  await until(() => logs.every(({ log }) => log.includes('job queued 1')));
  assert.deepEqual(fake.streams.map(stream => stream.call.headers['portaqor-job-key']).sort(), [one.key, two.key].sort());
  assert.equal(fake.streams[0]?.call.headers['authorization'], undefined);
  assert.throws(() => visitor.follow({ jobs: [one, two] }, {}), { code: 'invalid' });
  assert.throws(() => visitor.follow({ jobs: [one], scopes }, {}), { code: 'invalid' });
  assert.throws(() => visitor.follow({ scopes }, {}), { code: 'invalid' });
  assert.throws(() => visitor.follow({}, {}), { code: 'invalid' });
});

test('a job that is read is not read a second time beside it, however often the server says to read again', async () => {
  times.poll = 10;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  let reads = 0;
  let answer = () => {};
  const held = new Promise<void>(done => (answer = done));
  fake.onRead = async () => {
    reads++;
    await held;
    return undefined as never;
  };
  fake.lastStream.send('reset', { reason: 'delayed' });
  await until(() => log.filter(line => line === 'reset').length >= 30);
  assert.equal(reads, 1);
  fake.lastStream.send('ready', { refused: [] }, '2');
  await wait(30);
  fake.jobs.set(job, { id: job, state: 'succeeded', version: 2 });
  answer();
  await until(() => log.includes('job succeeded 2'));
  await wait(50);
  // What was asked for during the read is read once more, because the answer can be older than the question.
  assert.equal(reads, 2);
});

test('failing reads of a job do not pile up while the server is behind', async () => {
  times.poll = 20;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  let reads = 0;
  fake.onRead = () => {
    reads++;
    return problem(429, 'limited');
  };
  fake.lastStream.send('reset', { reason: 'delayed' });
  await wait(600);
  assert.ok(log.filter(line => line === 'reset').length >= 10, 'the page is told to read again and again');
  assert.ok(reads <= 600 / times.poll + 2, `${reads} reads: at most one for each pause`);
});

test('a page that follows again when its session has ended is told that too, and keeps no stream', async () => {
  const client = connect();
  let again: ReturnType<typeof record> | undefined;
  const first = record(client, { scopes }, { onEnd: () => (again ??= record(client)) });
  await until(() => first.log.includes('ready'));
  // The portal session ends and the server sees it: the next request of the page is told.
  fake.user = null;
  fake.expireTokens();
  await assert.rejects(client.run('case.list'), { code: 'sign_in' });
  await until(() => fake.streams[0]?.closed);
  await until(() => again?.log.includes('end sign_in'));
  assert.equal(again?.log.includes('ready'), false);
  assert.equal(fake.streams.length, 1, 'nothing runs on the stream of the user who has gone');
});

test('a page that follows again after a refused stream gets an answer of its own', async () => {
  let refuse = true;
  fake.onOpen = () => {
    if (!refuse) return undefined as never;
    refuse = false;
    return problem(400, 'invalid');
  };
  const client = connect();
  let again: ReturnType<typeof record> | undefined;
  const ended: string[] = [];
  record(client, { scopes }, { onEnd: error => (ended.push(error.code), (again = record(client))) });
  await until(() => ended.includes('invalid'));
  await until(() => again?.log.includes('ready'));
});

test('a malformed job event cannot hide a valid update with a lower version', async () => {
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  fake.lastStream.send('job', { id: job, version: 9 });
  fake.lastStream.send('job', { id: job, state: 'running', version: 2 });
  fake.lastStream.send('message', { type: 'done', data: {} });
  await until(() => log.at(-1)?.startsWith('message'));
  assert.deepEqual(log.filter(line => line.startsWith('job')), ['job running 1', 'job running 2']);
});

test('a late initial read cannot delay cancellation after the stream supplied newer progress', async () => {
  let release = () => {};
  const held = new Promise<void>(done => (release = done));
  const path = `jobs/${job}`;
  fake.onRead = async () => {
    await held;
    return { json: fake.jobs.get(job) };
  };
  fake.jobs.set(job, { id: job, state: 'queued', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => fake.callsTo(path).length === 1);
  fake.lastStream.send('job', { id: job, state: 'running', version: 2 });
  await until(() => log.includes('job running 2'));
  release();
  await wait(50);
  assert.equal(fake.callsTo(path).length, 1, 'no repeat GET for progress already shown');
  fake.jobs.set(job, { id: job, state: 'cancelled', version: 3 });
  fake.lastStream.send('job', { id: job, state: 'cancelled', version: 3 });
  await until(() => log.includes('job cancelled 3'));
  assert.equal(fake.callsTo(path).length, 2);
  assert.ok(!log.includes('job queued 1'));
});

test('a final job notification keeps reading past incomplete or stale answers', async () => {
  times.poll = 10;
  fake.jobs.set(job, { id: job, state: 'running', version: 1 });
  const { log } = record(connect(), { jobs: [job] });
  await until(() => log.includes('job running 1'));
  const answers = [{}, { id: job, state: 'running', version: 1 }, { id: job, state: 'succeeded', version: 2 }];
  fake.onRead = () => ({ json: answers.shift() });
  fake.lastStream.send('job', { id: job, state: 'succeeded', version: 2 });
  await until(() => log.includes('job succeeded 2'));
});

test('a long Retry-After cannot overflow a job retry timer', async () => {
  times.poll = 10;
  fake.onRead = () => problem(429, 'limited', {}, { 'Retry-After': '3000000' });
  record(connect(), { jobs: [job] });
  await until(() => fake.callsTo(`jobs/${job}`).length > 0);
  await wait(50);
  assert.equal(fake.callsTo(`jobs/${job}`).length, 1);
});

test('closing the client from onEnd does not end the same subscription twice', async () => {
  fake.onOpen = () => problem(400, 'invalid');
  const client = connect();
  const ended: string[] = [];
  record(client, { scopes }, { onEnd: error => {
    ended.push(error.code);
    client.close();
  } });
  await until(() => ended.length > 0);
  assert.deepEqual(ended, ['invalid']);
});

test('visitor subscriptions never combine different jobs even when the wrong key is reused', async () => {
  const client = connect({ clientId: undefined });
  const first = await client.startJob('case.report');
  const second = client.job(ada, first.key);
  const a = record(client, { jobs: [first] });
  const b = record(client, { jobs: [second] });
  await until(() => a.log.includes('ready') && b.log.includes('ready'));
  assert.equal(fake.streams.length, 2);
  assert.deepEqual(fake.streams.map(s => s.call.json.jobs).sort(), [[first.id], [second.id]].sort());
});

test('visitor unsubscribe releases a stream and preserves Retry-After on remount', async t => {
  const deferred = t.mock.method(Pace.prototype, 'defer');
  const client = connect({ clientId: undefined });
  const job = await client.startJob('case.report', {}, { remember: 'report' });
  const first = record(client, { jobs: [job] });
  await until(() => first.log.includes('ready'));
  const attempts: number[] = [];
  fake.onOpen = () => {
    attempts.push(performance.now());
    if (attempts.length > 1) return undefined as never;
    return problem(503, 'unavailable', {}, { 'Retry-After': '1' });
  };
  fake.lastStream.drop();
  // The dropped stream already reported 'connecting'. Wait for the retry to receive the actual delay.
  await until(() => deferred.mock.calls.some(({ arguments: [line, delay] }) => line === 'events ' + job.id && delay === 1));
  assert.equal(attempts.length, 1);
  first.close();
  const resumed = await client.resumeJob('report');
  assert.ok(resumed);
  const next = record(client, { jobs: [resumed] });
  await until(() => next.log.includes('ready'));
  assert.ok(attempts[1]! - attempts[0]! >= 990);
  assert.equal(fake.lastStream.call.json.after, null);
  next.close();
  client.forgetJob('report', resumed);
  await until(() => fake.lastStream.closed);
});

test('passing a job from another client never sends its key to a different backend', async () => {
  const other = await fakePortaqor();
  const visitor = connect({ clientId: undefined });
  const job = await visitor.startJob('case.report');
  const second = connect({ clientId: undefined, url: other.apiUrl });
  try {
    assert.throws(() => second.follow({ jobs: [job] }, {}), { code: 'invalid' });
    await wait(20);
    assert.deepEqual(other.calls, []);
  } finally {
    second.close();
    await other.stop();
  }
});

test('the simulated stream is closed to further callbacks as soon as it ends', async () => {
  const follow = record(connect());
  await until(() => follow.log.includes('ready'));
  const stream = fake.lastStream;
  stream.end('time');
  assert.equal(stream.closed, true);
  follow.close();
});

test('an outage before the first connection is told once, with its reason, and the recovery as well', async () => {
  let down = true;
  fake.onOpen = () => (down ? problem(503, 'unavailable') : undefined) as never;
  const errors: unknown[] = [];
  const client = connect();
  const { log } = record(client, { scopes }, {
    onMode: (mode, error) => {
      log.push(mode);
      errors.push(error?.code);
    },
  });
  await until(() => fake.callsTo('events').length >= 4);
  assert.deepEqual(log, ['connecting']);
  assert.deepEqual(errors, ['unavailable']);

  // A component that mounts during the outage hears of it too.
  const late = record(client, { scopes: other });
  await until(() => late.log.length > 0);
  const calls = fake.callsTo('events').length;
  await until(() => fake.callsTo('events').length >= calls + 2);
  assert.deepEqual(late.log, ['connecting']);
  assert.deepEqual(log, ['connecting']);

  down = false;
  await until(() => log.includes('ready') && late.log.includes('ready'));
  assert.deepEqual(log, ['connecting', 'live', 'ready']);
  assert.deepEqual(late.log, ['connecting', 'live', 'ready']);
  assert.deepEqual(errors, ['unavailable', undefined]);
});

test('a server that cannot be reached at all is an outage of the network', async () => {
  let down = true;
  fake.onOpen = () => (down ? { drop: true } : undefined) as never;
  const modes: unknown[] = [];
  connect().mount({ scopes }, { onMode: (mode, error) => modes.push([mode, error?.code]) });
  await until(() => fake.callsTo('events').length >= 3);
  assert.deepEqual(modes, [['connecting', 'network']]);
  down = false;
  await until(() => modes.length === 2);
  assert.deepEqual(modes[1], ['live', undefined]);
});

test('each outage is told once, and the planned end of a stream is none', async () => {
  times.healthy = 0;
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  for (let i = 2; i <= 4; i++) {
    fake.lastStream.end('time');
    await until(() => fake.streams.length === i);
  }
  await wait(30);
  assert.ok(!log.includes('connecting'), log.join());

  let down = true;
  fake.onOpen = () => (down ? problem(503, 'unavailable') : undefined) as never;
  for (let outage = 1; outage <= 2; outage++) {
    down = true;
    const calls = fake.callsTo('events').length;
    fake.lastStream.drop();
    await until(() => fake.callsTo('events').length >= calls + 3);
    down = false;
    const before = log.length;
    await until(() => log.at(-1) === 'ready' && log.length > before);
    assert.deepEqual(log.slice(before), ['live', 'ready']);
    assert.equal(log.filter(line => line === 'connecting').length, outage);
  }
});

test('a page that follows again from its end is not told of a failure that is not its own', async t => {
  // Even the shortest backoff must let the failed token turn unwind before the next request.
  const random = crypto.getRandomValues.bind(crypto);
  t.mock.method(crypto, 'getRandomValues', (words: ArrayBufferView<ArrayBuffer>) =>
    words instanceof Uint32Array ? words.fill(0) : random(words));
  fake.user = null;
  const client = connect();
  let next: ReturnType<typeof record> | undefined;
  record(client, { scopes }, {
    onEnd: () => {
      fake.user = ada;
      next ??= record(client);
    },
  });
  await until(() => next?.log.includes('ready'));
  assert.deepEqual(next?.log, ['live', 'ready']);
});

test('presence changes reach the followers of the key, and a mounted view once it is ready', async () => {
  const client = connect();
  const mine: unknown[] = [], others: unknown[] = [], seen: unknown[] = [];
  const { log } = record(client, { scopes }, { onPresence: change => mine.push(change) });
  record(client, { scopes: other }, { onPresence: change => others.push(change) });
  client.mount({ scopes }, { onPresence: change => seen.push(change) });
  await until(() => log.includes('ready'));
  fake.lastStream.send('presence', { scope: 'case', key: ada }, '2');
  fake.lastStream.send('presence', { scope: 'case' }, '3');
  await until(() => seen.length === 1);
  await wait(10);
  assert.deepEqual(mine, [{ scope: 'case', key: ada }]);
  assert.deepEqual(seen, mine);
  assert.deepEqual(others, []);
  assert.deepEqual(reported, []);
});

test('a page over the limit whose questions are refused as well is told', async () => {
  times.poll = 10;
  fake.onOpen = () => problem(429, 'limited');
  const { log } = record(connect());
  await until(() => log.length > 0);
  await until(() => fake.callsTo('events').length >= 4);
  assert.deepEqual(log, ['connecting']);
});

test('after failed attempts a page reads again, and after a lost connection only what it missed', async () => {
  const { log } = record(connect());
  await until(() => log.includes('ready'));
  fake.lastStream.drop();
  await until(() => log.length === 4);
  await wait(20);
  assert.deepEqual(log, ['live', 'ready', 'connecting', 'live']);
  let down = true;
  fake.onOpen = () => (down ? problem(503, 'unavailable') : undefined) as never;
  const calls = fake.callsTo('events').length;
  fake.lastStream.drop();
  await until(() => fake.callsTo('events').length >= calls + 2);
  down = false;
  await until(() => log.length === 7);
  assert.deepEqual(log.slice(4), ['connecting', 'live', 'ready']);
});

test('a component that starts while the client waits out an outage is told at once', async () => {
  fake.onOpen = () => problem(503, 'unavailable', {}, { 'Retry-After': '60' });
  const client = connect();
  const { log } = record(client);
  await until(() => log.length > 0);
  const late = record(client, { scopes: other });
  await until(() => late.log.length > 0);
  assert.deepEqual([log, late.log, fake.callsTo('events').length], [['connecting'], ['connecting'], 1]);
});

test('input during a long outage does not repeat the signal', async () => {
  times.silence = 30;
  fake.onOpen = () => problem(503, 'unavailable');
  const { log } = record(connect());
  await until(() => log.length > 0);
  for (let i = 0; i < 3; i++) {
    await wait(50);
    input();
  }
  await wait(20);
  assert.deepEqual(log, ['connecting']);
});

test('after an outage in which requests hang, the page gets a stream again', async () => {
  const client = connect();
  await signIn(client);
  const { ready, tokenRequest } = times;
  // Both attempts must reach the fake even when the runner pauses while opening a socket.
  Object.assign(times, { ready: 250, tokenRequest: 500, poll: 10 });
  fake.onOpen = () => ({ hang: true });
  const { log } = record(client, { scopes }, {
    onMode(mode) {
      log.push(mode);
      if (mode === 'connecting') {
        // Only the simulated outage uses short timeouts. The healthy stream has the usual time to answer.
        Object.assign(times, { ready, tokenRequest });
        fake.onOpen = undefined;
      }
    },
  });
  await until(() => log.includes('ready'));
  assert.deepEqual(fake.callsTo('events').map(call => call.headers['accept']),
    ['text/event-stream', 'application/json; presence=1', 'text/event-stream']);
  assert.deepEqual(log, ['connecting', 'live', 'ready']);
});

test('a token provider over its own limit is an outage from the first attempt', async () => {
  times.poll = 5000;
  const { log } = record(connect({ tokenProvider: () => Promise.reject(new PortaqorError('limited')) }));
  await until(() => log.length > 0);
  assert.deepEqual(log, ['connecting']);
});

test('a page that opens in the background asks for nothing until it is shown', async () => {
  times.hidden = 20;
  page.visibilityState = 'hidden';
  const client = connect();
  const { log } = record(client);
  let reads = 0;
  client.mount({ scopes: other }, { read: async () => { reads++; } });
  await wait(100);
  assert.deepEqual([fake.tokenRequests.length, fake.callsTo('events').length, reads, log], [0, 0, 0, ['paused']]);
  show('visible');
  await until(() => log.includes('ready') && reads === 1);
  await wait(30);
  assert.deepEqual([fake.tokenRequests.length, fake.callsTo('events').length, reads, log], [1, 1, 1, ['paused', 'live', 'ready']]);

  // The time in the background counts only for a page that has been seen.
  times.hidden = 5000;
  show('hidden');
  await wait(30);
  show('visible');
  await wait(30);
  assert.equal(fake.callsTo('events').length, 1);
});

test('a page that waits for a job is told of an outage', async () => {
  const client = connect();
  fake.onOpen = () => problem(503, 'unavailable');
  const seen: unknown[] = [];
  const stop = new AbortController();
  const finished = client.job(ada).finished(undefined, { signal: stop.signal, onMode: (mode, error) => seen.push(mode, error?.code) });
  await until(() => seen.length > 0);
  assert.deepEqual(seen, ['connecting', 'unavailable']);
  stop.abort(new Error('left'));
  await assert.rejects(finished, /left/);
});

test('a page that hears who comes and goes returns within a second after a lost connection', async () => {
  // Any other page would now wait for minutes.
  Object.assign(times, { reconnect: 600_000, reconnectMost: 600_000, presence: 700, healthy: 0 });
  const { log } = record(connect(), undefined, { onPresence: () => {} });
  await until(() => log.includes('ready'));
  const lost = Date.now();
  fake.streams[0]!.drop();
  await until(() => fake.callsTo('events').length === 2);
  assert.ok(Date.now() - lost < 1000);
});

test('a progress event racing the initial read cannot hide the cancellation right', async () => {
  const client = connect();
  let release = () => {};
  const held = new Promise<void>(resolve => { release = resolve; });
  fake.onRead = async () => {
    await held;
    return { json: { id: job, type: 'report', state: 'running', version: 2, percent: 40, can: { cancel: false } } };
  };
  const seen: JobState[] = [];
  client.follow({ jobs: [job] }, { onJob: state => seen.push(state) });
  await until(() => fake.callsTo('jobs/' + job).length);
  fake.lastStream.send('job', { id: job, state: 'running', version: 2, percent: 40 }, '2');
  await until(() => seen.length);
  release();
  await until(() => seen.at(-1)?.can?.cancel === false);
  assert.equal(seen.at(-1)?.type, 'report');
});

test('a fresh read after reset updates cancellation rights even when the version has not changed', async () => {
  const client = connect();
  fake.jobs.set(job, { id: job, type: 'report', state: 'running', version: 1, can: { cancel: true } });
  const seen: boolean[] = [];
  client.follow({ jobs: [job] }, { onJob: state => seen.push(state.can!.cancel) });
  await until(() => seen.length);
  fake.jobs.set(job, { id: job, type: 'report', state: 'running', version: 1, can: { cancel: false } });
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => seen.length === 2);
  assert.deepEqual(seen, [true, false]);
});

test('closing a stream releases its reader even when fetch ignores abort, preserving split UTF-8 before close', async t => {
  let cancelled = false;
  const text = 'event: ready\ndata: {}\n\nevent: message\ndata: {"type":"job.note","data":"🌊"}\n\n';
  t.mock.method(globalThis, 'fetch', async () => new Response(new ReadableStream({
    start(controller) {
      for (const byte of new TextEncoder().encode(text)) controller.enqueue(Uint8Array.of(byte));
    },
    cancel() { cancelled = true; },
  }), { headers: { 'Content-Type': 'text/event-stream' } }));
  const { close, log } = record(connect({ tokenProvider: fake.tokenProvider }), { messages: true });
  await until(() => log.some(line => line.includes('🌊')));
  close();
  assert.equal(cancelled, true);
});

test('resource loads do not reinstall input listeners for every frame', t => {
  const add = t.mock.method(globalThis, 'addEventListener');
  connect();
  const initial = add.mock.callCount();
  for (let i = 0; i < 50; i++) page.dispatchEvent(new Event('load'));
  assert.equal(add.mock.callCount(), initial);
});

test('removing a duplicate polling subscriber leaves the poll timer and remaining scopes alone', async () => {
  const client = connect({ liveTransport: 'poll', pollInterval: 10 });
  const first = record(client, { scopes });
  const second = record(client, { scopes });
  await until(() => first.log.includes('ready') && second.log.includes('ready'));
  second.close();
  await wait(times.gather * 4);
  assert.equal(fake.callsTo('events').length, 1);
  // A real change of topics still requests the new set without waiting for the timer.
  const next = record(client, { scopes: [{ name: 'other', key: ada }] });
  await until(() => next.log.includes('ready'));
  assert.equal(fake.callsTo('events').length, 2);
  first.close();
  await until(() => fake.callsTo('events').length === 3);
  assert.deepEqual(fake.callsTo('events').at(-1)?.json.scopes, [{ name: 'other', key: ada }]);
});

test('a hidden poll pauses at once when the server no longer grants a hidden lease', async () => {
  const client = connect({ liveTransport: 'poll', hiddenAfter: 0, keepPresenceWhenHidden: true, hiddenPollInterval: 60 });
  let active = true;
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], present: active } });
  const first = record(client, { scopes });
  await until(() => first.log.includes('ready'));
  show('hidden');
  active = false;
  const next = record(client, { scopes: [{ name: 'other', key: ada }] });
  await until(() => fake.callsTo('events').length >= 2 && (first.log.includes('paused') || next.log.includes('ready')));
  assert.equal(first.log.at(-1), 'paused');
  assert.ok(!next.log.includes('ready'));
  show('visible');
  await until(() => first.log.at(-1) === 'reset' && next.log.includes('ready'));
});
