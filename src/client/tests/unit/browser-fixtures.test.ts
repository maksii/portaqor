import assert from 'node:assert/strict';
import { test } from 'node:test';
import { leavePage } from '../browser-fixtures.ts';

test('a failed WebDriver navigation still closes the test servers and fails the check', async () => {
  const failure = new Error('navigation failed');
  let stopped = 0;
  const portal = { stop() { stopped++; return Promise.resolve(); } };
  await assert.rejects(leavePage(() => Promise.reject(failure), portal), failure);
  assert.equal(stopped, 1);
});
