// From the first visit to a finished import, on two portals of one Dataverse: what "docker compose up" promises.
import { accountId, caseId } from '../../samples/environment/mirage/model.mjs';
import { ordersWith, orderNumber, rows, update } from './data.mjs';
import { askStatus, backend, calls, choose, expect, portals, signIn, startImport, test } from './pw.mjs';

for (const missingMarker of [false, true]) test(`a delayed stream cannot announce an opening from before this visit (${missingMarker ? 'without' : 'with'} marker recovery)`, async ({ open }) => {
  const page = await open('ada');
  const other = await open('bram');
  const own = await open(null, '/cases', { context: page.context() });
  for (const watcher of [other, own]) await watcher.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    window.orders = [];
    await new Promise((resolve, reject) => portaqor.follow({ scopes: [{ name: 'page', key: 'orders' }] }, {
      onReady: resolve, onEnd: reject,
      onMessage(message) { if (message.scope === 'page') window.orders.push([message.type, message.data]); },
    }));
  });
  // Control the order of frames on this tab and simulate an unavailable marker-only operation.
  await page.addInitScript(missingMarker => {
    const send = window.fetch;
    window.recoveries = [];
    window.fetch = async (url, options) => {
      if (String(url).endsWith('/orders.opened.marker')) {
        window.recoveries.push(JSON.parse(options.body));
        if (missingMarker) return new Response('', { status: 404 });
      }
      if (!String(url).endsWith('/events')) return send(url, options);
      return new Response(new ReadableStream({
        start(controller) {
          window.deliver = (event, data) => controller.enqueue(new TextEncoder().encode(
            `event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
          window.deliver('ready', { refused: [] });
        },
      }), { headers: { 'Content-Type': 'text/event-stream' } });
    };
  }, missingMarker);
  const opening = page.waitForResponse(r => r.request().method() === 'POST' && r.url().endsWith('/operations/orders.opened'));
  await page.goto(portals.customers + '/orders');
  const response = await opening;
  expect(response.status()).toBe(200);
  const { visitId } = response.request().postDataJSON();
  const restored = missingMarker ? null : page.waitForResponse(r => r.request().method() === 'POST' && r.url().endsWith('/orders.opened.marker'));
  await page.evaluate(() => {
    window.deliver('reset', { reason: 'delayed' });
    window.deliver('reset', { reason: 'delayed' });
    window.deliver('message', { scope: 'page', key: 'orders', type: 'visit.started', data: { visitId: crypto.randomUUID() } });
    window.deliver('message', { scope: 'page', key: 'orders', type: 'page.opened', data: {} });
    window.deliver('ready', { refused: [] });
    // This banner proves the earlier frames have reached the page.
    window.deliver('message', { type: 'maintenance', data: { startsAt: new Date(Date.now() + 600_000) } });
  });
  await expect(page.locator('[data-maintenance]')).toHaveText(/^Planned maintenance/);
  if (missingMarker) await expect(page.locator('#opened')).toHaveText('Page opening notices are unavailable.');
  else {
    await expect(page.locator('#opened')).toBeEmpty();
    expect((await restored).status()).toBe(200);
  }
  await page.evaluate(async () => {
    window.deliver('reset', { reason: 'position' });
    const { portaqor } = await import('/sample.js');
    await portaqor.run('maintenance.announce', { minutes: 15 });
  });
  for (const watcher of [other, own]) await expect(watcher.locator('header [data-maintenance]')).toHaveText(/^Planned maintenance/);
  expect(await other.evaluate(() => window.orders)).toEqual([['page.opened', {}]]);
  const marker = ['visit.started', { visitId }];
  expect(await own.evaluate(() => window.orders)).toEqual(missingMarker ? [marker] : [marker, marker]);
  expect(await page.evaluate(() => window.recoveries)).toEqual([{ visitId }]);
  const before = await page.locator('[data-maintenance]').textContent();
  await page.evaluate(visitId => {
    window.deliver('message', { scope: 'page', key: 'orders', type: 'visit.started', data: { visitId } });
    window.deliver('message', { scope: 'page', key: 'orders', type: 'page.opened', data: {} });
    // If both markers arrive the second must leave this valid notice in place.
    window.deliver('message', { scope: 'page', key: 'orders', type: 'visit.started', data: { visitId } });
    window.deliver('message', { type: 'maintenance', data: { startsAt: new Date(Date.now() + 1_800_000) } });
  }, visitId);
  await expect(page.locator('[data-maintenance]')).not.toHaveText(before);
  await expect(page.locator('#opened')).toHaveText('Someone else opened this page.');
});

test('maintenance reaches a signed-in page before its first case list arrives and when it is empty', async ({ open }) => {
  const ada = await open('ada');
  const idle = await open(null);
  const held = Promise.withResolvers(), asked = Promise.withResolvers();
  await idle.route(`${backend}/**/operations/case.list`, async (route) => {
    asked.resolve();
    await held.promise;
    await route.continue();
  });
  const connected = idle.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith('/events'));
  const announce = (minutes) => ada.evaluate(async (minutes) => {
    const { portaqor } = await import('/sample.js');
    await portaqor.run('maintenance.announce', { minutes });
  }, minutes);
  const banner = idle.locator('header [data-maintenance]');
  try {
    await signIn(idle, 'dario');
    await asked.promise;
    const stream = await connected;
    expect(stream.status()).toBe(200);
    // The upgrade rehearsal runs this same page with the released 1.0.0 client.
    const version = await idle.evaluate(async () => (await import('/portaqor-client.js')).version);
    expect(stream.request().headers()['portaqor-client']).toBe(version);
    const scopes = version.startsWith('1.0.') ? [{ name: 'page', key: 'notices' }] : [];
    expect(stream.request().postDataJSON()).toEqual({ jobs: [], scopes, after: null });
    await announce(10);
    await expect(banner).toHaveText(/^Planned maintenance starts at /);
  } finally {
    held.resolve();
  }
  await expect(idle.locator('#list-message')).toHaveText('You have no cases.');
  const previous = await banner.textContent();
  await announce(30);
  await expect(banner).not.toHaveText(previous);
  await expect(banner).toHaveText(/^Planned maintenance starts at /);
});

test('a resumed report receives public notices on its own job stream with either client', async ({ open }) => {
  const publisher = await open('ada');
  const visitor = await open(null, '/status');
  // Resume from the tab as the sample does after a reload. The job key stays in the page.
  const id = await visitor.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const job = await portaqor.startJob('case.report', { caseNumber: 'C-1008', postcode: '90108', captcha: 'person' }, { remember: 'report' });
    if (!portaqor.resumeJob) sessionStorage.setItem('report', JSON.stringify([job.id, job.key]));
    return job.id;
  });
  const held = Promise.withResolvers(), reading = Promise.withResolvers();
  await visitor.route(`${backend}/**/jobs/${id}`, async route => {
    reading.resolve();
    await held.promise;
    await route.continue();
  });
  const streaming = visitor.waitForRequest(request => request.method() === 'POST' && request.url().endsWith('/events'));
  try {
    await visitor.reload();
    const request = await streaming;
    expect(request.postDataJSON()).toEqual({ jobs: [id], scopes: [], after: null });
    expect(request.headers()['portaqor-job-key']).toBeTruthy();
    expect(request.headers().authorization).toBeUndefined();
    await reading.promise;
    await publisher.evaluate(async () => (await import('/sample.js')).portaqor.run('maintenance.announce', { minutes: 10 }));
    await expect(visitor.locator('[data-maintenance]')).toHaveText(/^Planned maintenance starts at /);
  } finally {
    held.resolve();
  }
  await expect(visitor.locator('#message .badge')).toBeVisible();
  expect(await visitor.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    return sessionStorage.getItem('report') === null && !await portaqor.resumeJob?.('report');
  })).toBe(true);
});

test('from the first visit to an import that a second person approves @every-browser', async ({ open }) => {
  const ada = await open(null, '/orders');
  await expect(ada.getByRole('heading', { name: 'You are signed out' })).toBeVisible();
  await ada.getByRole('link', { name: 'Sign in' }).click();
  await choose(ada, 'ada');
  await ada.waitForURL((url) => url.pathname.replace(/\/$/, '') === '/orders');

  const [first, second] = [orderNumber(), orderNumber()];
  const started = calls(ada);
  // The helper clicks the button twice: one import starts.
  const own = await startImport(ada, 'orders.csv', Buffer.from(`${first};10.50\n${second};20\nnot an order\n`));
  await expect(own.locator('.state')).toHaveText('Waiting for approval');
  expect(started.filter((call) => call.method === 'POST' && call.url.endsWith('/jobs/orders.import'))).toHaveLength(1);
  // The one who started it cannot approve it, so the page gives a link for somebody else instead of a button.
  await expect(own.getByRole('button', { name: 'Approve' })).toBeHidden();
  const link = await own.getByRole('link', { name: 'Approval link' }).getAttribute('href');

  // The approver follows the link while signed out, and comes back to it after the sign-in.
  const bram = await open(null, link);
  await bram.getByRole('link', { name: 'Sign in' }).click();
  await choose(bram, 'bram');
  await bram.waitForURL((url) => url.search === new URL(link, portals.customers).search);
  const asked = bram.locator(`#jobs li[data-job="${await own.getAttribute('data-job')}"]`);
  await asked.getByRole('button', { name: 'Approve' }).click();

  for (const entry of [own, asked]) {
    await expect(entry.locator('.state')).toHaveText('Finished', { timeout: 60_000 });
    await expect(entry.locator('.result')).toHaveText('2 imported, 1 not imported.');
  }
  const orders = await ordersWith([first, second]);
  expect(orders.map((order) => [order.smp_number, order.smp_total]).sort()).toEqual([[first, 10.5], [second, 20]].sort());
  expect(orders.every((order) => order._smp_accountid_value === accountId(2))).toBe(true);
});

test('two portals on one Dataverse, the access table, the public form and a webhook @every-browser', async ({ open }) => {
  // On "partners" no table permission gives this person a case: rows of smp_access do, with all accounts below them.
  // The public form may have to wait for its limit for one address.
  test.setTimeout(240_000);
  const petra = await open('petra', '/cases', { portal: 'partners' });
  await expect(petra.getByText('You have no cases.')).toBeVisible();
  const desk = await petra.evaluate(async () => {
    const { createClient } = await import('/portaqor-client.js');
    const { backend, site, clientId } = document.body.dataset;
    const client = createClient({ url: backend, site, clientId });
    return (await client.run('desk.cases', { search: '' })).items.map((row) => row.smp_number);
  });
  expect(desk).toEqual(expect.arrayContaining(['C-1001', 'C-1003', 'C-1004']));

  const visitor = await open(null, '/status');
  await askStatus(visitor, 'C-1004', '90104');
  await expect(visitor.locator('#message')).toHaveText('Broken window: Active');

  // A change that staff make in Dataverse reaches the open list: Dataverse tells the backend with a webhook.
  const ada = await open('ada');
  const row = ada.locator('#cases tr').filter({ hasText: 'C-1007' });
  await expect(row).toContainText('Loading bay light flickers');
  const id = caseId(7);
  const [{ smp_title: before }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${id}`);
  try {
    await update(`smp_cases(${id})`, { smp_title: 'Changed by staff' });
    await expect(row).toContainText('Changed by staff', { timeout: 30_000 });
  } finally {
    await update(`smp_cases(${id})`, { smp_title: before });
  }
});

test('a search without a match does not tell a person with cases that there are none', async ({ open }) => {
  const ada = await open('ada', '/cases');
  const message = ada.locator('#list-message');
  const search = async (text) => {
    await ada.getByLabel('Title contains').fill(text);
    await ada.getByRole('button', { name: 'Search' }).click();
  };
  await search('no case is called this');
  await expect(message).toHaveText('No matching cases. Try a different title or clear the search.');
  await search('');
  await expect(ada.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
  await expect(message).toBeEmpty();
});
