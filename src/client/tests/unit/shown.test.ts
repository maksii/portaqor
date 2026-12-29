import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ShownJobs } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, bram, type FakeStream } from '../../testing/index.ts';
import { connect, fake, reported, setup, until, wait } from './page.ts';

setup();

const job = '0c000000-0000-4000-8000-0000000000a1';
const second = '0c000000-0000-4000-8000-0000000000a2';
const scope = { name: 'order', key: ada };
const topics = { scopes: [scope] };
const list = (type: string, ...jobs: object[]) => ({ scope: 'order', key: ada, type, jobs });

/** Starts each stream as the server does: `ready` first, and the lists soon after. */
function starts(...lists: object[]): void {
  fake.onStream = stream => {
    stream.send('ready', { refused: [], shown: true }, '1');
    stream.send('shown', { lists });
  };
}

const event = (stream: FakeStream, state: string, version: number, more: object = {}, id = job, type = 'export') =>
  stream.send('shown', { scope: 'order', key: ada, type, job: { id, state, version, ...more } });

/** Follows and collects what the page is told, without the IDs of the scope. */
function follow(from = connect(), what: object = topics) {
  const told: ShownJobs['jobs'][] = [];
  const view = from.mount(what, {
    onShownJobs: shown => {
      assert.deepEqual([shown.scope, shown.key], ['order', ada]);
      told.push(shown.jobs);
    },
  });
  return { told, view };
}

test('a page sees start, progress and end of a job that somebody else started', async () => {
  starts(list('export'), list('copy'));
  const { told } = follow();
  await until(() => fake.streams.length);
  await wait(30);
  // Nothing to show is no news.
  assert.deepEqual(told, []);

  const stream = fake.lastStream;
  event(stream, 'queued', 1, { startedBy: bram });
  event(stream, 'running', 2, { startedBy: bram });
  event(stream, 'running', 3, { percent: 40, startedBy: bram });
  event(stream, 'queued', 1, {}, second, 'copy');
  event(stream, 'ended', 4, { percent: 100, startedBy: bram });
  await until(() => told.length === 5);
  const shown = { id: job, type: 'export', startedBy: bram };
  const other = { id: second, type: 'copy', state: 'queued' };
  assert.deepEqual(told, [
    [{ ...shown, state: 'queued' }], [{ ...shown, state: 'running' }], [{ ...shown, state: 'running', percent: 40 }],
    [{ ...shown, state: 'running', percent: 40 }, other], [other],
  ]);
  assert.deepEqual(reported, []);
});

test('jobs that run already are told after onReady, also to a view that comes later, and older news changes nothing', async () => {
  starts(list('export', { id: job, state: 'running', version: 5, percent: 60 }));
  const client = connect();
  const first = follow(client);
  await until(() => first.told.length === 1);
  event(fake.lastStream, 'running', 4, { percent: 40 });
  event(fake.lastStream, 'running', 5, { percent: 60 });
  await wait(30);
  const now = [[{ id: job, type: 'export', state: 'running', percent: 60 }]];
  assert.deepEqual(first.told, now);

  const later = follow(client);
  await until(() => later.told.length === 1);
  assert.deepEqual(later.told, now);
  assert.equal(fake.streams.length, 1);
  // Each view has its own copy.
  first.told[0]![0]!.percent = 1;
  assert.deepEqual(later.told, now);
  assert.equal(first.told.length, 1);
});

test('the lists of a new connection replace the old ones, and a server without them clears the page', async () => {
  starts(list('export', { id: job, state: 'running', version: 2 }), list('copy', { id: second, state: 'waiting', version: 1 }));
  const { told } = follow();
  await until(() => told.length === 1);
  assert.equal(told[0]?.length, 2);

  // The end of the first job happened while the page was away, and the server names only what the user may still see.
  starts(list('copy', { id: second, state: 'waiting', version: 1 }));
  fake.lastStream.drop();
  await until(() => told.length === 2);
  assert.deepEqual(told[1], [{ id: second, type: 'copy', state: 'waiting' }]);

  fake.onStream = stream => stream.send('ready', { refused: [] }, '1');
  fake.lastStream.drop();
  await until(() => told.length === 3);
  assert.deepEqual(told[2], []);
});

test('a page that polls gets the complete lists with each answer', async () => {
  Object.assign(times, { ready: 60, poll: 20 });
  fake.onStream = stream => stream.raw(': padding\n\n');
  let shown: object[] = [list('export', { id: job, state: 'running', version: 2, percent: 10 })];
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], shown } });
  const { told } = follow();
  await until(() => told.length === 1);
  shown = [list('export')];
  await until(() => told.length === 2);
  assert.deepEqual(told, [[{ id: job, type: 'export', state: 'running', percent: 10 }], []]);
});

test('the fake for tests of a page shows jobs, and only to those who follow the record', async () => {
  fake.showJobs('order', ada, [{ id: job, type: 'export', state: 'running', percent: 10 }]);
  const { told, view } = follow();
  await until(() => told.length === 1);
  fake.showJobs('order', bram, [{ id: second, type: 'export', state: 'running' }]);
  fake.showJobs('order', ada, [{ id: job, type: 'export', state: 'running', percent: 20 }]);
  fake.showJobs('order', ada, []);
  await until(() => told.length === 3);
  assert.deepEqual(told.map(jobs => jobs.map(({ percent }) => percent)), [[10], [20], []]);
  view.close();
  fake.showJobs('order', ada, [{ id: job, type: 'export', state: 'queued' }]);
  await wait(30);
  assert.equal(told.length, 3);
});

test('the own jobs can be filtered, and their record comes with them', async () => {
  const record = { table: 'smp_order', id: ada };
  const add = (id: string, more: object) => fake.jobs.set(id, { id, type: 'export', state: 'running', version: 1, ...more });
  add(job, { record });
  add(second, { type: 'copy', state: 'succeeded' });
  const client = connect();
  assert.equal((await client.jobs()).length, 2);
  const found = await client.jobs({ type: 'export', record: { table: 'smp_order', id: ada.toUpperCase() }, unfinished: true });
  assert.deepEqual(found.map(state => state.record), [record]);
  assert.deepEqual(fake.callsTo('jobs').map(call => call.query), [{}, { type: 'export', record: `smp_order:${ada}`, unfinished: 'true' }]);
  assert.deepEqual(await client.jobs({ type: 'other' }), []);
  await assert.rejects(client.jobs({ type: 'no name' }), { code: 'invalid' });
});

test('late progress cannot revive a finished job but a newer retry can', async () => {
  starts(list('export', { id: job, state: 'running', version: 3 }));
  const { told } = follow();
  await until(() => told.length);
  event(fake.lastStream, 'ended', 5);
  event(fake.lastStream, 'running', 4, { percent: 60 });
  event(fake.lastStream, 'queued', 6);
  await until(() => told.at(-1)?.[0]?.state === 'queued');
  assert.deepEqual(told.map(jobs => jobs[0]?.state), ['running', undefined, 'queued']);
});

test('views without a job handler keep the newest state for a later view without preparing each list', async t => {
  const client = connect();
  const stringify = t.mock.method(JSON, 'stringify');
  let ready = false;
  client.follow(topics, { onChanged: () => { ready = true; } });
  await until(() => fake.streams.length);
  const stream = fake.lastStream;
  for (let version = 1; version <= 20; version++) event(stream, 'running', version, { percent: version });
  stream.send('changed', { scope: 'order', key: ada });
  await until(() => ready);
  assert.equal(stringify.mock.calls.filter(({ arguments: [value] }) => Array.isArray(value) && value[0]?.id === job).length, 0);
  const later = follow(client);
  await until(() => later.told.length === 1);
  assert.equal(later.told[0]?.[0]?.percent, 20);
  assert.equal(fake.streams.length, 1);
});
