import path from 'node:path';
import { accountId, caseId } from '../../samples/environment/mirage/model.mjs';
import { changeSet, loadRows } from '../../samples/environment/tools.mjs';
import { unique, update } from './data.mjs';
import { reflow } from './reflow.mjs';
import { askStatus, backend, calls, expect, openCase, portals, scan, test } from './pw.mjs';

// Join the sample's own connection. Wait for readiness and keep only public message fields for assertions.
async function listen(page, scopes = []) {
  return page.evaluate(async (scopes) => {
    const { portaqor } = await import('/sample.js');
    const { version } = await import('/portaqor-client.js');
    // Client 1.0 can receive a broadcast while following a scope, including on an otherwise empty page.
    const topics = version.startsWith('1.0.')
      ? { scopes: scopes.length ? scopes : [{ name: 'page', key: 'notices' }] }
      : { messages: true, scopes };
    window.received = [];
    return new Promise((resolve, reject) => {
      portaqor.follow(topics, {
        onReady: () => resolve('ready'), onRefused: () => resolve('refused'), onEnd: reject,
        onMessage: (message) => window.received.push(message),
      });
    });
  }, scopes);
}
const messages = (page, name) => page.evaluate((type) => window.received.filter((message) => message.type === type), name);
const run = (page, operation, input) => page.evaluate(async ({ operation, input }) => {
  const { portaqor } = await import('/sample.js');
  try { return await portaqor.run(operation, input); }
  catch (error) { return error.code; }
}, { operation, input });

// The data and the notice travel separately. Wait for both before opening the next window.
async function visit(page, number) {
  const announced = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/operations/case.opened'));
  const dialog = await openCase(page, number);
  expect((await announced).status()).toBe(200);
  return dialog;
}
const opened = 'Someone else opened this page.';
const maintenance = /^Planned maintenance starts at .+\. Please save your work\.$/;
// The deployment rehearsal mounts the checkout read-only and writes Playwright output under /tmp.
const shot = (page, name) => page.screenshot({
  fullPage: true,
  path: process.env.PORTAQOR_TESTS_LOCAL === '1'
    ? test.info().outputPath(`${name}.png`)
    : path.join(import.meta.dirname, '../../artifacts/browser/shots', `${name}.png`),
});

async function noticeViews(page, name) {
  for (const colorScheme of ['light', 'dark']) {
    await page.emulateMedia({ colorScheme });
    for (const width of [1280, 768, 320]) {
      await page.setViewportSize({ width, height: 800 });
      expect(await page.evaluate(reflow)).toBeUndefined();
      await shot(page, `${name}-${colorScheme}-${width}`);
      expect(await scan(page)).toEqual([]);
    }
  }
}

test('Show more leaves a topic for the dialog as the reader moves beyond the first 49 cases', async ({ open }) => {
  const name = unique();
  const cases = Array.from({ length: 51 }, (_, i) => ({
    smp_caseid: crypto.randomUUID(), smp_number: `L-${name}-${101 + i}`, smp_title: `List ${name} item ${101 + i}`,
    smp_accountid: accountId(2),
  }));
  // Populate the fixture before opening the page, without queuing 51 creation webhooks during the test.
  await loadRows('smp_case', cases);
  try {
    const publisher = await open('ada', '/orders');
    const page = await open('bram', '/orders');
    const requests = [];
    page.on('request', (request) => {
      if (request.method() === 'POST' && request.url().endsWith('/events')) requests.push(request.postDataJSON().scopes);
    });
    await page.goto(portals.customers + '/cases');
    const search = page.locator('#search input[name=search]');
    const more = page.getByRole('button', { name: 'Show more' });
    await search.fill(`List ${name}`);
    await search.press('Enter');
    const rows = page.locator('#cases tr');
    await expect(rows).toHaveCount(25);
    await expect(rows.first()).toContainText(cases[0].smp_number);
    await more.click();
    await expect(rows).toHaveCount(50);
    await more.click();
    await expect(rows).toHaveCount(51);
    await expect(more).toBeHidden();
    const followed = () => requests.at(-1)?.map(scope => scope.key).sort();
    const list = cases.slice(0, 49).map(row => row.smp_caseid);
    await expect.poll(followed).toEqual([...list].sort());
    const last = cases[50], previous = cases[49];
    const dialog = await visit(page, last.smp_number);
    await expect.poll(followed).toEqual([...list, last.smp_caseid].sort());
    await update(`smp_cases(${cases[48].smp_caseid})`, { smp_title: `List ${name} updated` });
    await expect(rows.nth(48)).toContainText(`List ${name} updated`, { timeout: 30_000 });
    await dialog.getByRole('button', { name: 'Close' }).click();
    await visit(page, previous.smp_number);
    await expect.poll(followed).toEqual([...list, previous.smp_caseid].sort());
    // A maintenance message after the old visit confirms it has passed the reader's stream.
    expect(await run(publisher, 'case.opened', { caseId: last.smp_caseid, visitId: crypto.randomUUID() })).toEqual({});
    await run(publisher, 'maintenance.announce', { minutes: 10 });
    await expect(dialog.locator('[data-maintenance]')).toHaveText(maintenance);
    await expect(dialog.locator('#opened')).toBeEmpty();
    expect(await run(publisher, 'case.opened', { caseId: previous.smp_caseid, visitId: crypto.randomUUID() })).toEqual({});
    await expect(dialog.locator('#opened')).toHaveText(opened);
    expect(requests.every(scopes => scopes.length <= 50)).toBe(true);
    await page.close();
  } finally {
    await changeSet('main', cases.map(row => ({ method: 'DELETE', path: `smp_cases(${row.smp_caseid})` })));
  }
});

test('a delayed opening response cannot block a later visitor on the live stream', async ({ open }) => {
  const ada = await open('ada');
  const bram = await open('bram');
  const held = Promise.withResolvers(), committed = Promise.withResolvers();
  await ada.route(`${backend}/**/operations/case.opened`, async (route) => {
    const response = await route.fetch();
    committed.resolve(response.status());
    await held.promise;
    await route.fulfill({ response });
  });
  try {
    const dialog = await openCase(ada, 'C-1001');
    expect(await committed.promise).toBe(200);
    await visit(bram, 'C-1001');
    await expect(dialog.locator('#opened')).toHaveText(opened);
    await expect(bram.locator('#opened')).toBeEmpty();
  } finally {
    held.resolve();
  }
});

test('the private visit marker and later openings share one scope when contact messages are held', async ({ open }) => {
  const ada = await open('ada');
  const bram = await open('bram');
  const scope = { name: 'case', key: caseId(1) };
  const elsewhere = await open(null, '/orders', { context: ada.context() });
  expect(await listen(ada, [scope])).toBe('ready');
  expect(await listen(bram, [scope])).toBe('ready');
  expect(await listen(elsewhere)).toBe('ready');
  // Reproduce the effect of a delayed contact permission on this dialog. Keep its scoped messages flowing.
  await ada.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const follow = portaqor.follow.bind(portaqor);
    portaqor.follow = (topics, handlers) => follow(topics, {
      ...handlers,
      onMessage(message) { if (message.scope) handlers.onMessage?.(message); },
    });
  });
  const dialog = await visit(ada, 'C-1001');
  await visit(bram, 'C-1001');
  await expect.poll(() => messages(ada, 'page.opened')).toHaveLength(1);
  await expect(dialog.locator('#opened')).toHaveText(opened);
  const expected = { type: 'visit.started', scope: 'case', key: scope.key, data: { visitId: expect.any(String) } };
  expect(await messages(ada, 'visit.started')).toEqual([expected]);
  await expect.poll(() => messages(bram, 'visit.started')).toEqual([expected]);
  expect(await messages(bram, 'visit.started')).not.toEqual(await messages(ada, 'visit.started'));
  expect(await messages(elsewhere, 'visit.started')).toEqual([]);
  expect(await messages(ada, 'page.opened')).toEqual([{ type: 'page.opened', scope: 'case', key: scope.key, data: {} }]);
});

test('a reader can recover after losing both visit markers without announcing an extra visit', async ({ open }) => {
  const ada = await open('ada'), bram = await open('bram');
  const scope = { name: 'case', key: caseId(1) };
  for (const page of [ada, bram]) expect(await listen(page, [scope])).toBe('ready');
  // Let the independent listeners see both markers. Only the dialog loses them to a stream reset.
  await ada.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const follow = portaqor.follow.bind(portaqor);
    let lost = 0;
    portaqor.follow = (topics, handlers) => follow(topics, {
      ...handlers,
      onMessage(message) {
        if (message.type === 'visit.started' && lost++ < 2) handlers.onReset();
        else handlers.onMessage?.(message);
      },
    });
  });
  const dialog = await visit(ada, 'C-1001');
  await expect.poll(() => messages(ada, 'visit.started')).toHaveLength(2);
  const [original, replacement] = await messages(ada, 'visit.started');
  expect(replacement).toEqual(original);
  const title = dialog.getByLabel('Title', { exact: true });
  await title.fill('An unsaved title');
  const other = await visit(bram, 'C-1001');
  await expect.poll(() => messages(ada, 'page.opened')).toHaveLength(1);
  await expect(dialog.locator('#opened')).toHaveText(/save your work.*reopen this case/i);
  await expect(dialog.locator('#opened')).toBeVisible();
  await expect(title).toHaveValue('An unsaved title');
  expect(await messages(bram, 'page.opened')).toEqual([{ type: 'page.opened', scope: 'case', key: scope.key, data: {} }]);
  expect(await messages(ada, 'visit.started')).toHaveLength(2);

  await dialog.getByRole('button', { name: 'Close' }).click();
  await visit(ada, 'C-1001');
  await expect(other.locator('#opened')).toHaveText(opened);
  await expect(dialog.locator('#opened')).toBeEmpty();
  await other.getByRole('button', { name: 'Close' }).click();
  await visit(bram, 'C-1001');
  await expect(dialog.locator('#opened')).toHaveText(opened);
});

test('simultaneous orders visits use stream order, regardless of the response clocks', async ({ open }) => {
  const ada = await open('ada'), bram = await open('bram');
  const both = Promise.withResolvers();
  let arrived = 0;
  async function visitOrders(page) {
    await page.route(`${backend}/**/operations/orders.opened`, async (route) => {
      if (++arrived === 2) both.resolve();
      await both.promise;
      const response = await route.fetch();
      // An old page compared the time in this response to the incoming event. Both clocks appear far ahead.
      await route.fulfill({ response, json: { ...await response.json(), at: Number.MAX_SAFE_INTEGER } });
    });
    const answer = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/operations/orders.opened'));
    await page.goto(portals.customers + '/orders');
    expect((await answer).status()).toBe(200);
  }
  await Promise.all([visitOrders(ada), visitOrders(bram)]);
  // This later event on both streams tells us that both opening transactions have passed.
  await run(ada, 'maintenance.announce', { minutes: 15 });
  for (const page of [ada, bram]) await expect(page.locator('[data-maintenance]')).toHaveText(maintenance);
  const notices = await Promise.all([ada, bram].map((page) => page.locator('#opened').textContent()));
  expect(notices.sort()).toEqual(['', opened]);
  expect(arrived).toBe(2);
});

test('a queued close cannot cancel the new visit or leave the previous subscription active', async ({ open }) => {
  const ada = await open('ada');
  const bram = await open('bram');
  await visit(ada, 'C-1001');
  const requests = calls(ada);
  // A native close event is queued. Make the next selection before the browser dispatches it.
  await ada.evaluate((id) => {
    document.getElementById('close').click();
    document.querySelector(`button[data-key="${id}"]`).click();
  }, caseId(2));
  await expect(ada.locator('#case-heading')).toHaveText('Case C-1002');
  await visit(bram, 'C-1001');
  await bram.getByRole('button', { name: 'Close' }).click();
  await expect(ada.locator('#opened')).toBeEmpty();
  await visit(bram, 'C-1002');
  await expect(ada.locator('#opened')).toHaveText(opened);
  expect(requests.filter((r) => r.method === 'POST' && r.url.endsWith('/operations/case.opened'))).toHaveLength(1);
});

test('another contact opens the same case, with no identity or draft shared @every-browser', async ({ open }) => {
  const ada = await open('ada');
  const scope = { name: 'case', key: caseId(1) };
  expect(await listen(ada, [scope])).toBe('ready');
  const first = await visit(ada, 'C-1001');
  const draft = first.getByLabel('Title', { exact: true });
  await draft.fill('Unsaved draft');
  const second = await open(null, '/cases', { context: ada.context() });
  await visit(second, 'C-1001');
  const bram = await open('bram');
  const other = await visit(bram, 'C-1002');
  await other.getByRole('button', { name: 'Close' }).click();
  const cleo = await open('cleo');
  expect(await listen(cleo, [scope])).toBe('refused');
  expect(await run(cleo, 'case.opened', { caseId: scope.key, visitId: crypto.randomUUID() })).toBe('denied');
  expect(await run(cleo, 'case.opened.marker', { caseId: scope.key, visitId: crypto.randomUUID() })).toBe('denied');
  await expect(first.locator('#opened')).toBeEmpty();

  await visit(bram, 'C-1001');
  for (const page of [ada, second]) await expect(page.locator('#opened')).toHaveText(opened);
  await expect(bram.locator('#opened')).toBeEmpty();
  await expect(draft).toHaveValue('Unsaved draft');
  if (test.info().project.name === 'chromium') {
    await shot(ada, 'case-opened');
    await noticeViews(ada, 'case-opened');
    await expect(draft).toBeFocused();
    await expect(draft).toBeInViewport({ ratio: 1 });
  }
  expect(await messages(ada, 'page.opened')).toEqual([{ type: 'page.opened', scope: 'case', key: scope.key, data: {} }]);
  // Only Ada's two tabs sent markers back to this contact.
  expect(await messages(ada, 'visit.started')).toHaveLength(2);
  expect(await messages(cleo, 'page.opened')).toEqual([]);
  expect(await messages(cleo, 'visit.started')).toEqual([]);

  await first.getByRole('button', { name: 'Close' }).click();
  await visit(ada, 'C-1002');
  await expect(ada.locator('#opened')).toBeEmpty();
  await expect(bram.locator('#opened')).toBeEmpty();
});

test('the orders page has its own opening notice without a record or job @every-browser', async ({ open }) => {
  const ada = await open('ada');
  const bram = await open('bram');
  for (const page of [ada, bram]) {
    const announced = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/operations/orders.opened'));
    await page.goto(portals.customers + '/orders');
    expect((await announced).status()).toBe(200);
  }
  await expect(ada.locator('#opened')).toHaveText(opened);
  await expect(bram.locator('#opened')).toBeEmpty();
  await ada.goto(portals.customers + '/cases');
  await expect(ada.locator('#opened')).toBeEmpty();
});

test('maintenance reaches every connected tab on this site, including one without cases or jobs @every-browser', async ({ open }) => {
  const publisher = await open('ada');
  const orders = await open('bram', '/orders');
  const reader = await open(null, '/cases', { context: orders.context() });
  const dialog = await visit(reader, 'C-1002');
  const idle = await open('dario');
  await expect(idle.locator('#list-message')).toHaveText('You have no cases.');
  const partner = await open('petra', '/cases', { portal: 'partners' });
  const field = await open('ada2', '/cases', { portal: 'field' });
  const connected = [publisher, orders, reader, idle];
  for (const page of [...connected, partner, field]) expect(await listen(page)).toBe('ready');
  await expect(reader.locator('#announce')).toHaveCount(0);
  expect(await run(reader, 'maintenance.announce', { minutes: 15 })).toBe('denied');
  expect(await run(publisher, 'maintenance.announce', { minutes: 0 })).toBe('invalid');
  await publisher.getByText('Planned maintenance', { exact: true }).click();
  await publisher.getByRole('button', { name: 'Send notice' }).click();
  await expect(publisher.locator('#sent')).toHaveText('Notice sent.');
  for (const page of connected) {
    await expect(page.locator('header [data-maintenance]')).toHaveText(maintenance);
    expect(await messages(page, 'maintenance')).toEqual([{ type: 'maintenance', data: { startsAt: expect.any(String) } }]);
  }
  await expect(dialog.getByRole('status').filter({ hasText: maintenance })).toBeVisible();
  await expect(dialog.locator('#opened')).toBeEmpty();
  if (test.info().project.name === 'chromium') {
    await reader.setViewportSize({ width: 360, height: 800 });
    expect(await dialog.evaluate((element) => element.scrollWidth - element.clientWidth)).toBe(0);
    await shot(reader, 'maintenance-dialog');
    await shot(publisher, 'maintenance-publisher');
    const [notice] = await messages(publisher, 'maintenance');
    const zone = await publisher.evaluate(startsAt => new Intl.DateTimeFormat(undefined, { timeZoneName: 'short' })
      .formatToParts(new Date(startsAt)).find(part => part.type === 'timeZoneName').value, notice.data.startsAt);
    await expect(publisher.locator('header [data-maintenance]')).toContainText(zone);
    expect(await scan(publisher)).toEqual([]);
    expect(await scan(reader)).toEqual([]);
    await noticeViews(reader, 'maintenance-dialog');
    await noticeViews(publisher, 'maintenance-publisher');
  }
  const late = await open('cleo');
  expect(await listen(late)).toBe('ready');
  // A second broadcast must reach the newcomer too, without stacking banners in the other pages.
  await run(publisher, 'maintenance.announce', { minutes: 30 });
  await expect(late.locator('header [data-maintenance]')).toHaveText(maintenance);
  expect(await messages(late, 'maintenance')).toHaveLength(1);
  const current = await late.locator('header [data-maintenance]').textContent();
  for (const page of connected) await expect(page.locator('header [data-maintenance]')).toHaveText(current);
  for (const page of [partner, field]) {
    await expect(page.locator('header [data-maintenance]')).toBeEmpty();
    expect(await messages(page, 'maintenance')).toEqual([]);
  }
});

test('a fast clock cannot hide a one-minute warning or a slow clock revive an expired replay', async ({ open }) => {
  const publisher = await open('ada'), reader = await open('bram');
  const dialog = await visit(reader, 'C-1001');
  expect(await listen(reader)).toBe('ready');
  const header = reader.locator('header [data-maintenance]');
  const copy = dialog.locator('[data-maintenance]');
  await reader.clock.setFixedTime(Date.now() + 120_000);
  expect(await run(publisher, 'maintenance.announce', { minutes: 1 })).toEqual({});
  await expect.poll(() => messages(reader, 'maintenance')).toHaveLength(1);
  await expect(header).toHaveText(maintenance);
  await expect(copy).toBeVisible();
  const current = await header.textContent();
  await expect(copy).toHaveText(current);

  // A missed notice started thirty seconds ago. Replaying it must leave the current notice alone.
  await reader.clock.setFixedTime(Date.now() - 120_000);
  await reader.evaluate(async (startsAt) => {
    const { maintenance } = await import('/sample.js');
    maintenance({ type: 'maintenance', data: { startsAt } });
  }, new Date(Date.now() - 30_000).toISOString());
  await expect(header).toHaveText(current);
  await expect(copy).toHaveText(current);
});

test('a reconnect catches up without announcing another visit', async ({ open }) => {
  const publisher = await open('ada');
  expect(await listen(publisher)).toBe('ready');
  const bram = await open('bram');
  const requests = calls(bram);
  const announced = bram.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/operations/orders.opened'));
  await bram.goto(portals.customers + '/orders');
  expect((await announced).status()).toBe(200);

  // Following a new topic replaces the stream. Pause the replacement before it reaches the server.
  const held = Promise.withResolvers(), waiting = Promise.withResolvers();
  await bram.route(`${backend}/**/events`, async (route) => {
    waiting.resolve(route.request().postDataJSON().after);
    await held.promise;
    await route.continue();
  });
  const reconnect = listen(bram, [{ name: 'case', key: caseId(1) }]);
  try {
    expect(await waiting.promise).toBeTruthy();
    await run(publisher, 'maintenance.announce', { minutes: 10 });
    await expect(publisher.locator('header [data-maintenance]')).toHaveText(maintenance);
  } finally {
    held.resolve();
  }
  expect(await reconnect).toBe('ready');
  await expect(bram.locator('header [data-maintenance]')).toHaveText(maintenance);
  expect(requests.filter((r) => r.method === 'POST' && r.url.endsWith('/operations/orders.opened'))).toHaveLength(1);
});

test('a visitor hears maintenance only while following a report with its key', async ({ open }) => {
  const publisher = await open('ada');
  expect(await listen(publisher)).toBe('ready');
  const visitor = await open(null, '/status');
  const held = Promise.withResolvers(), reading = Promise.withResolvers();
  await visitor.route(`${backend}/**/jobs/*`, async (route) => {
    if (route.request().method() === 'GET') {
      reading.resolve();
      await held.promise;
    }
    await route.continue();
  });
  try {
    await askStatus(visitor, 'C-1009', '90109', { button: 'Create a report', path: '/jobs/case.report' });
    await reading.promise;
    await run(publisher, 'maintenance.announce', { minutes: 10 });
    await expect(visitor.locator('[data-maintenance]')).toHaveText(maintenance);
    await expect(publisher.locator('header [data-maintenance]')).toHaveText(maintenance);
  } finally {
    held.resolve();
  }
  await expect(visitor.locator('#message')).toHaveText(/^Supplier delivery late: /);
  const previous = await visitor.locator('[data-maintenance]').textContent();
  await run(publisher, 'maintenance.announce', { minutes: 30 });
  await expect(publisher.locator('header [data-maintenance]')).not.toHaveText(previous);
  await expect(visitor.locator('[data-maintenance]')).toHaveText(previous);
});
