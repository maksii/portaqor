import type { Page } from '@playwright/test';
import type { Client } from '../../src/index.ts';
import { ada, bram, type FakePortaqor } from '../../testing/index.ts';
import { clientPage, expect, readLog, test } from './portal.ts';

declare const portaqor: Client;
declare const follow: (topics: object) => { close(): void };
declare const log: string[];

const scope = { scopes: [{ name: 'case', key: ada }] };
const twoDays = 48 * 60 * 60 * 1_000;
const connections = (fake: FakePortaqor) => fake.streams.filter(stream => !stream.closed).length;

async function subscribe(page: Page) {
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
}

test('signing out ends both tabs in this profile and leaves the same user active in another', async ({
  page, context, browser, portal,
}) => {
  const { fake } = portal;
  const profile = await browser.newContext();
  try {
    await profile.addCookies([{ name: 'session', value: 'independent', url: fake.portalUrl }]);
    const second = await context.newPage();
    const separate = await profile.newPage();
    const html = clientPage(`clientId: 'portaqor', jobStorage: () => sessionStorage`);
    const tabs = [page, second, separate];
    const jobs: string[] = [];
    for (const tab of tabs) {
      await portal.open(html, { page: tab });
      await subscribe(tab);
      jobs.push(await tab.evaluate(async () => (await portaqor.startJob('case.report', {}, { remember: 'report' })).id));
    }
    const resume = (tab: Page) => tab.evaluate(async () => (await portaqor.resumeJob('report'))?.id);
    expect(new Set(jobs).size).toBe(3);
    expect(await Promise.all(tabs.map(resume))).toEqual(jobs);
    expect(fake.tokenRequests).toHaveLength(3);
    expect(connections(fake)).toBe(3);

    fake.user = call => call.headers['cookie'] === 'session=independent' ? ada : null;
    await page.evaluate(() => portaqor.endSession());
    await expect.poll(() => readLog(page)).toEqual(['live', 'ready', 'end sign_in', 'signedout']);
    await expect.poll(() => readLog(second)).toEqual(['live', 'ready', 'paused', 'end sign_in', 'signedout']);
    for (const tab of [page, second]) {
      expect(await tab.evaluate(() => sessionStorage.length)).toBe(0);
    }
    await expect.poll(() => connections(fake)).toBe(1);
    expect(fake.tokenRequests).toHaveLength(4);
    fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
    await expect.poll(() => readLog(separate)).toEqual(['live', 'ready', `changed ${ada}`]);
    await separate.reload();
    expect(await resume(separate)).toBe(jobs[2]);
    expect(fake.tokenRequests).toHaveLength(5);
  } finally {
    await profile.close();
  }
  await expect.poll(() => connections(fake)).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('only tabs sharing the session scope recheck a sign-out hint while the portal is still signed in', async ({
  page, context, portal,
}) => {
  const { fake } = portal;
  const sibling = await context.newPage();
  const unrelated = await context.newPage();
  for (const tab of [page, sibling, unrelated]) {
    const name = tab === unrelated ? 'reports' : 'cases';
    await portal.open(clientPage(`clientId: 'portaqor', sessionScope: '${name}'`), { page: tab });
    await subscribe(tab);
  }
  const checks: string[] = [];
  for (const [name, tab] of Object.entries({ sibling, unrelated })) {
    tab.on('request', request => {
      if (request.url().endsWith('/_services/auth/token')) checks.push(name);
    });
  }
  // Hold the answer until the sibling has actually disconnected. The other app must still be live.
  let release = () => {};
  const pending = new Promise<undefined>(resolve => { release = () => resolve(undefined); });
  fake.tokenAnswer = () => pending;
  try {
    await page.evaluate(() => portaqor.endSession());
    await expect.poll(() => fake.tokenRequests.length).toBe(4);
    await expect.poll(() => connections(fake)).toBe(1);
    expect(await readLog(sibling)).toEqual(['live', 'ready', 'paused']);
    fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
    await expect.poll(() => readLog(unrelated)).toEqual(['live', 'ready', `changed ${ada}`]);
  } finally {
    release();
  }
  await expect.poll(() => readLog(sibling)).toEqual(['live', 'ready', 'paused', 'live', 'reset']);
  expect(fake.lastStream.call.json.after).toBe('1');
  expect(connections(fake)).toBe(2);
  expect(checks).toEqual(['sibling']);
  expect(fake.tokenRequests).toHaveLength(4);
  expect(portal.problems).toEqual([]);
});

test('a page restored after two days waits for live authorization before reading the form once', async ({ page, portal }) => {
  const { fake } = portal;
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(topics => {
    let count = 0;
    portaqor.mount(topics, {
      read: async () => ++count,
      onData: n => log.push('read ' + n),
      onReset: () => log.push('reset'),
    });
  }, scope);
  await expect.poll(() => readLog(page)).toEqual(['read 1']);
  await page.evaluate(() => void dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true })));
  await expect.poll(() => connections(fake)).toBe(0);
  fake.expireTokens();
  await page.clock.fastForward(twoDays);
  expect(fake.tokenRequests).toHaveLength(1);
  fake.onStream = stream => stream.send('reset', { reason: 'position' });
  await page.evaluate(() => {
    dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
    dispatchEvent(new Event('online'));
    dispatchEvent(new Event('focus'));
  });
  await expect.poll(() => fake.streams.length).toBe(2);
  expect(fake.lastStream.call.json.after).toBe('1');
  expect(await readLog(page)).toEqual(['read 1']);
  fake.lastStream.send('ready', { refused: [] }, '8');
  await expect.poll(() => readLog(page)).toEqual(['read 1', 'reset', 'read 2']);
  expect(fake.tokenRequests).toHaveLength(2);
  expect(fake.refusedTokens).toBe(0);
  expect(connections(fake)).toBe(1);
  expect(portal.problems).toEqual([]);
});

test('a different account after a long freeze cannot submit the original form', async ({ page, portal }) => {
  const { fake } = portal;
  await page.clock.install();
  await portal.open(clientPage());
  await subscribe(page);
  await page.evaluate(() => void document.dispatchEvent(new Event('freeze')));
  await expect.poll(() => connections(fake)).toBe(0);
  fake.user = bram;
  fake.expireTokens();
  await page.clock.fastForward(twoDays);
  const result = await page.evaluate(async () => {
    document.dispatchEvent(new Event('resume'));
    return portaqor.run('case.save', {}).catch((error: { code: string }) => error.code);
  });
  expect(result).toBe('other_user');
  await expect.poll(() => readLog(page)).toContain('otheruser');
  expect(fake.callsTo('operations/case.save')).toHaveLength(0);
  expect(fake.streams).toHaveLength(1);
  expect(fake.tokenRequests).toHaveLength(2);
  expect(portal.problems).toEqual([]);
});

test('navigating away and back repeatedly leaves only the current page subscribed', async ({ page, portal }) => {
  const { fake } = portal;
  const html = clientPage() + `<script type="module">follow(${JSON.stringify(scope)});</script>`;
  await portal.open(html, { address: '/case' });
  await expect.poll(() => readLog(page)).toContain('ready');
  for (let visit = 2; visit <= 4; visit++) {
    await portal.open('<p>Away</p>', { address: '/away' });
    await expect.poll(() => connections(fake)).toBe(0);
    await page.goBack();
    await expect.poll(() => connections(fake)).toBe(1);
    expect(fake.streams).toHaveLength(visit);
    // Browsers may restore a cached document or run the page again.
    const changes = async () => (await readLog(page)).filter(item => item === `changed ${ada}`).length;
    const before = await changes();
    fake.lastStream.send('changed', { scope: 'case', key: ada }, String(visit));
    await expect.poll(changes).toBe(before + 1);
  }
  await page.evaluate(() => portaqor.close());
  await expect.poll(() => connections(fake)).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('reopening a dialog in the same tab starts one fresh subscription each time', async ({ page, portal }) => {
  const { fake } = portal;
  await portal.open(clientPage());
  for (let visit = 1; visit <= 4; visit++) {
    await page.evaluate(({ topics, visit }) => {
      const dialog = window as unknown as { closeDialog?: () => void };
      dialog.closeDialog?.();
      const view = portaqor.mount(topics, {
        onReady: () => log.push('ready ' + visit),
        onChanged: () => log.push('changed ' + visit),
      });
      dialog.closeDialog = view.close;
    }, { topics: scope, visit });
    await expect.poll(() => readLog(page)).toContain('ready ' + visit);
    await expect.poll(() => connections(fake)).toBe(1);
    expect(fake.streams).toHaveLength(visit);
    expect(fake.lastStream.call.json.after).toBeNull();
    fake.lastStream.send('changed', { scope: 'case', key: ada }, 'p' + visit);
    await expect.poll(() => readLog(page)).toContain('changed ' + visit);
    expect(await readLog(page)).toHaveLength(visit * 2);
  }
  expect(fake.tokenRequests).toHaveLength(1);
  await page.evaluate(() => (window as unknown as { closeDialog: () => void }).closeDialog());
  await expect.poll(() => connections(fake)).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('reloading during an accepted upload restores its job without sending the input again', async ({ page, portal }) => {
  const { fake } = portal;
  const id = crypto.randomUUID();
  const running = { id, version: 1, state: 'running' };
  fake.onStart = () => {
    fake.jobs.set(id, running);
    return { hang: true };
  };
  await portal.open(clientPage(`clientId: 'portaqor', jobStorage: () => sessionStorage`));
  await page.evaluate(() => {
    void portaqor.startJob('case.import', { title: 'private draft' }, {
      remember: 'upload', file: new File(['private contents'], 'private.csv'),
    });
  });
  await expect.poll(() => fake.jobs.has(id)).toBe(true);
  const start = fake.callsTo('jobs/case.import')[0]!;
  expect(start.parts).toEqual(['input', 'file']);
  const key = start.headers['idempotency-key']!;
  expect(Boolean(key)).toBe(true);
  const stored = () => page.evaluate(() => JSON.stringify(sessionStorage));
  const pending = await stored();
  expect(pending.includes(key)).toBe(true);
  expect(pending.includes('private') || pending.includes(start.headers['authorization']!.slice(7))).toBe(false);

  fake.expireTokens();
  fake.onLookup = call => call.headers['idempotency-key'] === key ? { json: { id } } : { status: 204 };
  await page.reload();
  const status = () => page.evaluate(async () => (await portaqor.resumeJob('upload'))?.state());
  expect(await status()).toEqual(running);
  const lookup = fake.callsTo('job-starts/case.import')[0]!;
  expect(lookup.method).toBe('POST');
  expect(lookup.json).toEqual({});
  expect(lookup.headers['portaqor-job-key']).toBeUndefined();
  const confirmed = await stored();
  expect(confirmed.includes(id)).toBe(true);
  expect([key, 'private', lookup.headers['authorization']!.slice(7)].some(value => confirmed.includes(value))).toBe(false);

  await page.reload();
  expect(await status()).toEqual(running);
  expect(fake.callsTo('jobs/case.import').length).toBe(1);
  expect(fake.callsTo('job-starts/case.import').length).toBe(1);
  expect(fake.refusedTokens).toBe(0);
  expect(portal.problems).toEqual([]);
});

test('a write that is queued while the page is left is done exactly once by the next page', async ({ page, portal }) => {
  const { fake } = portal;
  const done = new Map<string, unknown>();
  let answers = false;
  fake.operations['order.read'] = () => ({ json: {} });
  fake.operations['order.note'] = ({ headers, json }) => {
    const key = headers['idempotency-key']!;
    if (!done.has(key)) done.set(key, json);
    return answers ? { json: {} } : { hang: true };
  };
  const html = clientPage(`clientId: 'portaqor', jobStorage: () => sessionStorage,
    onQueueResult: (write, error) => (window.results ??= []).push([write.name, write.input, error?.code])`);
  await portal.open('<p>Another page</p>', { address: '/other' });
  await portal.open(html);
  await page.evaluate(() => portaqor.run('order.read'));
  await page.evaluate(() => {
    void portaqor.queue('order.note', { text: 'from the first page' });
    location.href = '/other';
  });
  await page.waitForURL('**/other');
  await expect(page.getByText('Another page')).toBeVisible();
  answers = true;
  await portal.open(html);
  await expect.poll(() => page.evaluate(() => (window as unknown as { results?: unknown[] }).results))
    .toEqual([['order.note', { text: 'from the first page' }, undefined]]);
  expect([...done.values()]).toEqual([{ text: 'from the first page' }]);
  expect(await page.evaluate(() => sessionStorage.length)).toBe(0);
  expect(portal.problems).toEqual([]);
});
