import assert from 'node:assert/strict';
import { test } from 'node:test';
import { PortaqorError, type ErrorAction, type ErrorOutcome } from '../../src/index.ts';
import { ada, problem } from '../../testing/index.ts';
import { connect, fake, setup, until } from './page.ts';

setup();

async function failure(work: Promise<unknown>): Promise<PortaqorError> {
  const error = await work.then(() => undefined, (error: unknown) => error);
  assert.ok(error instanceof PortaqorError);
  return error;
}

test('every code tells whether the work may be done and what the page can offer', async () => {
  const codes: [number, string, ErrorOutcome, ErrorAction][] = [
    [400, 'invalid', 'not_done', 'fix_input'],
    [413, 'too_large', 'not_done', 'fix_input'],
    [415, 'wrong_type', 'not_done', 'fix_input'],
    [403, 'denied', 'not_done', 'none'],
    [422, 'key_reused', 'not_done', 'none'],
    [409, 'conflict', 'not_done', 'reload'],
    [429, 'limited', 'not_done', 'retry'],
    [409, 'outcome_unknown', 'unknown', 'reload'],
    [503, 'unavailable', 'unknown', 'reload'],
    [500, 'failed', 'unknown', 'none'],
    [409, 'of_the_future', 'unknown', 'none'],
    [409, 'constructor', 'unknown', 'none'],
  ];
  const client = connect();
  for (const [status, code, outcome, action] of codes) {
    fake.operations['x'] = () => problem(status, code);
    const error = await failure(client.run('x'));
    assert.deepEqual([error.code, error.outcome, error.action], [code, outcome, action]);
  }
  // Only with a waiting time does the server know that nothing has happened.
  fake.operations['waiting'] = () => problem(503, 'unavailable', {}, { 'Retry-After': '90' });
  const waiting = await failure(client.run('waiting'));
  assert.deepEqual([waiting.outcome, waiting.action], ['not_done', 'retry']);
});

test('a token that cannot be read before the first send means that nothing was done', async () => {
  fake.tokenAnswer = () => ({ drop: true });
  const error = await failure(connect().run('x'));
  assert.deepEqual([error.code, error.outcome, error.action], ['network', 'not_done', 'retry']);
  assert.equal(fake.calls.length, 0);
});

test('a lost answer stays unknown when a repetition is refused, also for the next equal call', async () => {
  let attempts = 0;
  fake.operations['x'] = () => ++attempts === 1 ? { drop: true } : problem(403, 'denied');
  const repeated = await failure(connect().run('x'));
  assert.equal(attempts, 2);
  assert.deepEqual([repeated.code, repeated.outcome], ['denied', 'unknown']);

  const client = connect();
  fake.operations['y'] = () => ({ drop: true });
  assert.equal((await failure(client.run('y', { a: 1 }))).outcome, 'unknown');
  fake.operations['y'] = () => problem(403, 'denied');
  assert.equal((await failure(client.run('y', { a: 1 }))).outcome, 'unknown');
  assert.equal((await failure(client.run('y', { a: 2 }))).outcome, 'not_done');
});

test('a read has never done anything, and one end of the session tells each call its own outcome', async () => {
  const client = connect();
  fake.onRead = () => ({ drop: true });
  assert.equal((await failure(client.job(ada).state())).outcome, 'not_done');

  let sent = false;
  fake.operations['x'] = () => { sent = true; return new Promise(() => {}); };
  const running = failure(client.run('x'));
  await until(() => sent);
  client.close();
  const ended = await running;
  assert.deepEqual([ended.code, ended.outcome], ['closed', 'unknown']);
  assert.equal((await failure(client.run('x'))).outcome, 'not_done');
});

test('reason and details of the backend arrive on the error and in the state of a job', async () => {
  const client = connect();
  fake.operations['x'] = () => problem(409, 'conflict', { reason: 'lines_closed', details: { lines: [2, 3] } });
  const error = await failure(client.run('x'));
  assert.equal(error.reason, 'lines_closed');
  assert.deepEqual(error.details, { lines: [2, 3] });

  fake.operations['x'] = () => problem(409, 'conflict', { reason: 7 });
  const plain = await failure(client.run('x'));
  assert.deepEqual([plain.reason, plain.details], [undefined, undefined]);

  const job = await client.startJob('case.report');
  Object.assign(fake.jobs.get(job.id)!, { state: 'failed', reason: 'file_gone', details: { file: 'a.csv' } });
  const state = await job.state();
  assert.deepEqual([state.reason, state.details], ['file_gone', { file: 'a.csv' }]);
});

test('tests of a page can create an error, and a page can choose its outcome', () => {
  const error = new PortaqorError('network');
  assert.deepEqual([error.name, error.message, error.status, error.outcome, error.action], ['PortaqorError', 'network', 0, 'unknown', 'retry']);
  assert.equal(new PortaqorError('network', 'Offline.', { outcome: 'not_done' }).outcome, 'not_done');
});

test('a later refusal cannot settle a lost answer under the same caller-supplied key', async () => {
  const client = connect();
  const key = crypto.randomUUID();
  fake.operations['x'] = () => ({ drop: true });
  assert.equal((await failure(client.run('x', {}, { key }))).outcome, 'unknown');
  fake.operations['x'] = () => problem(403, 'denied');
  assert.equal((await failure(client.run('x', {}, { key }))).outcome, 'unknown');
  assert.equal((await failure(client.run('x'))).outcome, 'not_done');
  assert.equal((await failure(client.run('x', {}, { key: crypto.randomUUID() }))).outcome, 'not_done');
});

test('an unexpected server failure keeps its uncertainty and key for a later retry', async () => {
  const client = connect();
  fake.operations['x'] = () => problem(500, 'failed');
  assert.equal((await failure(client.run('x'))).outcome, 'unknown');
  fake.operations['x'] = () => problem(403, 'denied');
  assert.equal((await failure(client.run('x'))).outcome, 'unknown');
  assert.equal(new Set(fake.calls.map(call => call.headers['idempotency-key'])).size, 1);
});
