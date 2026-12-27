import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Pace } from '../../src/pace.ts';
import { times } from '../../src/time.ts';

test('a return after two days releases expired retry and burst limits even if the steady clock slept', async t => {
  const pace = new Pace();
  const start = Date.now();
  for (let count = 0; count < times.burst; count++) await pace.turn('events');
  pace.defer('events', 3600);
  t.mock.method(Date, 'now', () => start + 2 * 86_400_000);
  await pace.turn('events', AbortSignal.timeout(200));
  pace.defer('events', 3600);
  await assert.rejects(pace.turn('events', AbortSignal.timeout(10)), { name: 'TimeoutError' });
});

test('an aborted wait and a backwards wall clock cannot bypass the retry delay', async t => {
  const pace = new Pace();
  const start = Date.now();
  pace.defer('events', 60);
  t.mock.method(Date, 'now', () => start - 86_400_000);
  await assert.rejects(pace.turn('events', AbortSignal.timeout(10)), { name: 'TimeoutError' });
  await assert.rejects(pace.turn('events', AbortSignal.timeout(10)), { name: 'TimeoutError' });
});
