// Run with node scripts/measure-live.mjs. Feed the live client a chunk at a time without HTTP or browser rendering.
import assert from 'node:assert/strict';
import { Live } from '../src/live.ts';

const encoder = new TextEncoder();
const packet = (event, data) => encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
const scope = { name: 'order', key: 'record' };
const topic = { scope: scope.name, key: scope.key };
const ready = packet('ready', { refused: [], shown: true });
const change = packet('changed', topic);
const jobs = Array.from({ length: 50 }, (_, i) => ({ id: String(i), state: 'running', version: 2, percent: 1 }));
const list = packet('shown', { lists: [{ ...topic, type: 'export', jobs }] });
const progress = (version, percent) => packet('shown', { ...topic, type: 'export', job: { ...jobs[0], version, percent } });
const updates = Array.from({ length: 2000 }, (_, i) => progress(i + 3, i % 100));

async function replay(chunks, views, changes, lists) {
  let index = 0, delivered = 0, entries = 0;
  const { promise, resolve, reject } = Promise.withResolvers();
  const stream = new ReadableStream({
    pull(controller) {
      if (index < chunks.length) controller.enqueue(chunks[index++]);
    },
  });
  const live = new Live({
    prepare: async () => {}, open: async () => new Response(stream), hidden: () => 0,
    unused() {}, accepted() {}, ended() {},
  });
  const subscriptions = Array.from({ length: views }, () => live.follow([], [scope], {
    ...(lists && { onShownJobs: shown => { entries += shown.jobs.length; } }),
    onEnd: reject,
    onChanged() { if (++delivered === changes * views) resolve(); },
  }, false));
  await promise;
  for (const subscription of subscriptions) subscription.close();
  assert.equal(entries, lists * jobs.length * views);
}

async function measure(name, ...work) {
  await replay(...work);
  const runs = [];
  for (let i = 0; i < 5; i++) {
    const start = performance.now();
    await replay(...work);
    runs.push(performance.now() - start);
  }
  console.log(`${name}  ${runs.toSorted((a, b) => a - b)[2].toFixed(1)} ms median`);
}

await measure('20,000 changes, one view', [ready, ...new Array(20_000).fill(change)], 1, 20_000, 0);
await measure('2,000 progress events, ten views without job handlers', [ready, list, ...updates, change], 10, 1, 0);
await measure('2,000 progress events, five job views', [ready, list, ...updates, change], 5, 1, 2001);
await measure('2,000 stale events, one job view', [ready, list, ...new Array(2000).fill(progress(1, 0)), change], 1, 1, 1);
