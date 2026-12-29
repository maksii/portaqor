import type { Page } from '@playwright/test';
import type { Client } from '../../src/index.ts';
import { ada, bram } from '../../testing/index.ts';
import { Inbox, listen } from './inbox.ts';
import { clientPage, expect, readLog, test } from './portal.ts';

declare const portaqor: Client;
declare const log: string[];

// Playwright considers all tabs focused, so emulate one tab losing and regaining focus.
async function focus(page: Page, active: boolean) {
  await page.evaluate(value => {
    Object.defineProperty(document, 'hasFocus', { value: () => value, configurable: true });
    dispatchEvent(new Event(value ? 'focus' : 'blur'));
  }, active);
}

test('a tab losing focus before delivery releases its claim to the newly active tab', async ({ context, page, portal }) => {
  const { fake } = portal;
  const inbox = new Inbox(fake);
  const next = await context.newPage();
  for (const tab of [page, next]) {
    await portal.open(clientPage(), { page: tab });
    await focus(tab, false);
    await listen(tab, ['review', 'announcement']);
  }
  // Delivery policy is per type. Both tabs still receive ordinary broadcasts on the same connection.
  for (const stream of fake.streams) stream.send('message', { type: 'announcement', data: 'all' }, '2');
  for (const tab of [page, next]) await expect.poll(() => readLog(tab)).toEqual(['ready', 'all']);
  expect(inbox.claims).toBe(0);
  const release = inbox.hold();
  const id = inbox.add('check this case');
  try {
    await focus(page, true);
    await expect.poll(() => inbox.leased.size).toBe(1);
    await focus(page, false);
  } finally {
    release();
  }
  await expect.poll(() => inbox.released).toEqual([id]);
  await focus(next, true);
  await expect.poll(() => inbox.acknowledged).toEqual([id]);
  expect(await readLog(page)).toEqual(['ready', 'all']);
  expect(await readLog(next)).toEqual(['ready', 'all', id]);
  expect(portal.problems).toEqual([]);
});

test('returning online and reloading catch missed hints without replaying settled notifications', async ({
  context, page, portal,
}) => {
  const { fake } = portal;
  const inbox = new Inbox(fake);
  await portal.open(clientPage());
  await listen(page);
  await expect.poll(() => inbox.claims).toBe(1);
  await context.setOffline(true);
  await expect.poll(() => page.evaluate(() => navigator.onLine)).toBe(false);
  const missed = inbox.add('while offline');
  await context.setOffline(false);
  await expect.poll(() => inbox.acknowledged).toEqual([missed]);
  expect(await readLog(page)).toEqual(['ready', missed]);

  const next = inbox.add('before reload');
  await page.reload();
  await listen(page);
  await expect.poll(() => inbox.acknowledged).toEqual([missed, next]);
  const claims = inbox.claims;
  inbox.hint();
  inbox.hint();
  await expect.poll(() => inbox.claims).toBeGreaterThan(claims);
  expect(await readLog(page)).toEqual(['ready', next]);
  expect(inbox.leased.size).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('an unfinished delivery survives losing the recipient and is reclaimed after the lease expires', async ({
  context, page, portal,
}) => {
  const { fake } = portal;
  const inbox = new Inbox(fake);
  const id = inbox.add('unfinished');
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(() => {
    portaqor.follow({ notifications: ['review'] }, {
      async onMessage(message) {
        log.push(String(message.deliveryId));
        await new Promise(() => {});
      },
    });
  });
  await expect.poll(() => readLog(page)).toEqual([id]);
  const next = await context.newPage();
  await portal.open(clientPage(), { page: next });
  await listen(next);
  await expect.poll(() => inbox.claims).toBe(2);
  expect(await readLog(next)).toEqual(['ready']);
  expect(inbox.acknowledged).toEqual([]);
  expect(inbox.leased.size).toBe(1);
  const [lease] = inbox.leased.keys();
  await page.clock.fastForward(11_000);
  await expect.poll(() => fake.callsTo('notifications').some(call => call.json.renew?.includes(lease))).toBe(true);

  await page.close();
  inbox.expire();
  inbox.hint();
  await expect.poll(() => inbox.acknowledged).toEqual([id]);
  expect(await readLog(next)).toEqual(['ready', id]);
  expect(inbox.leased.size).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('two case views route private deliveries separately while sharing a stream with job updates', async ({ page, portal }) => {
  const { fake } = portal;
  const inbox = new Inbox(fake);
  const first = inbox.add('first', ada);
  const second = inbox.add('second', bram);
  const id = '0c000000-0000-4000-8000-000000000003';
  fake.jobs.set(id, { id, state: 'running', version: 1 });
  await portal.open(clientPage());
  const mountViews = () => page.evaluate(({ keys, id }) => {
    for (const key of keys) {
      portaqor.mount({ scopes: [{ name: 'case', key }], notifications: ['review'] }, {
        onMessage: message => {
          if ('lease' in message) throw new Error('The lease is private to the client');
          log.push([key, message.key, message.deliveryId, message.data].join('/'));
        },
        onChanged: () => log.push('changed ' + key),
      });
    }
    portaqor.follow({ jobs: [id] }, { onJob: job => log.push('job ' + job.version) });
  }, { keys: [ada, bram], id });
  await mountViews();
  await expect.poll(() => inbox.acknowledged.slice().sort()).toEqual([first, second].sort());
  await expect.poll(() => readLog(page)).toContain('job 1');
  fake.lastStream.send('changed', { scope: 'case', key: bram }, '2');
  fake.jobs.set(id, { id, state: 'running', version: 2 });
  fake.lastStream.send('job', { id, state: 'running', version: 2 }, '3');
  await expect.poll(async () => (await readLog(page)).sort()).toEqual([
    `${ada}/${ada}/${first}/first`, `${bram}/${bram}/${second}/second`, 'changed ' + bram, 'job 1', 'job 2',
  ].sort());
  expect(fake.streams).toHaveLength(1);
  expect(fake.tokenRequests).toHaveLength(1);

  await page.reload();
  const next = inbox.add('after reload', ada);
  await mountViews();
  await expect.poll(async () => (await readLog(page)).sort()).toEqual([`${ada}/${ada}/${next}/after reload`, 'job 2'].sort());
  await expect.poll(() => inbox.acknowledged).toContain(next);
  expect(fake.streams).toHaveLength(2);
  await expect.poll(() => fake.streams[0]?.closed).toBe(true);
  expect(portal.problems).toEqual([]);
});
