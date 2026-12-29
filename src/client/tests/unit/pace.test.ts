import assert from 'node:assert/strict';
import { test } from 'node:test';
import { jitter, Pace, pause } from '../../src/pace.ts';
import { times } from '../../src/time.ts';
import { shortReconnectDelays } from '../browser-fixtures.ts';

test('the browser fixture controls even a third reconnect without changing nonce bytes', t => {
  // The third drop can otherwise take longer than the 15 second WebDriver wait.
  t.mock.method(crypto, 'getRandomValues', (words: Uint32Array | Uint8Array) => words.fill(15_001));
  assert.equal(pause(3), 15_001);
  shortReconnectDelays();
  for (const lost of [1, 2, 3]) assert.equal(pause(lost), 50);
  assert.deepEqual(crypto.getRandomValues(new Uint8Array(32)), new Uint8Array(32).fill(15_001));
  assert.deepEqual(crypto.getRandomValues(new Uint32Array(2)), new Uint32Array(2).fill(15_001));
});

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

test('retry jitter rejects excess values instead of giving the first milliseconds extra weight', t => {
  t.mock.method(crypto, 'getRandomValues', (words: Uint32Array) => words.fill(7));
  assert.equal(jitter(8), 7);
  assert.equal(jitter(5), 5); // No accepted sample. Take the full delay without retrying the generator forever.
  const draws = [7, 6, 5];
  t.mock.method(crypto, 'getRandomValues', (words: Uint32Array) => {
    words.set([...draws, 4, 0]);
    return words;
  });
  assert.equal(jitter(5), 4);
  assert.equal(jitter(1), 0);
  assert.equal(jitter(0), 0);
});
