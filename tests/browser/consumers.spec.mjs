// Run both samples as a customer would. Only the portal HTML and the files uploaded by its owner are fixtures.
// Authentication, permissions, streams, operation results and writes go through Mirage and the two real hosts.
import { execSync } from 'node:child_process';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { accountId, orderId } from '../../samples/environment/mirage/model.mjs';
import { changeSet, loadRows } from '../../samples/environment/tools.mjs';
import { stageClient } from './consumer-client.mjs';
import { rows, unique } from './data.mjs';
import { backend, choose, expect, portals, signIn, test } from './pw.mjs';

const root = path.resolve(import.meta.dirname, '../..');
const sample = name => readFile(path.join(root, 'samples/browser', name), 'utf8');
const scripts = {};

test.beforeAll(async () => {
  const folder = await mkdtemp(path.join(tmpdir(), 'pq-consumers-'));
  try {
    const env = { ...process.env, PORTAQOR_BROWSER_EXAMPLES: folder, npm_config_offline: 'true' };
    delete env.FORCE_COLOR;
    const cwd = await stageClient(root, folder);
    execSync('npm run build', { cwd, stdio: 'inherit', env });
    execSync('npm run pack:check', { cwd, stdio: 'inherit', env });
    for (const file of ['app.js', 'portaqor-client.classic.js', 'portaqor-browser.classic.js']) {
      scripts[file] = await readFile(path.join(folder, file), 'utf8');
    }
    scripts['case-form.js'] = await sample('case-form.js');
    scripts['case-board.js'] = await sample('case-board.js');
  } finally {
    await rm(folder, { recursive: true, force: true });
  }
});

test('one board combines parallel reads, chat, both notice policies and a checklist recovered on reload', async ({ open }) => {
  const caseId = crypto.randomUUID();
  const number = unique(), title = 'Board ' + number;
  const order = orderId(1), note = 'Filter changed ' + number;
  await loadRows('smp_case', [{ smp_caseid: caseId, smp_number: number, smp_title: title, smp_accountid: accountId(2) }]);
  const gate = Promise.withResolvers(), erp = Promise.withResolvers();
  try {
    const body = (await sample('case-board.html')).replace('https://api.example.com', backend)
      .replace('CASE_ID', caseId.toUpperCase()).replace('ORDER_ID', order);
    const classic = await visit(open, 'ada', body);
    const board = page => page.locator('portaqor-case-board');
    const button = (page, name) => board(page).getByRole('button', { name, exact: true });
    await expect(board(classic)).toContainText(title);
    await expect(board(classic)).toContainText('Viewing now: 1');
    // Headless tabs can both report focus. Only the typed page should claim a personal notice.
    const focus = (page, active) => page.evaluate(value => {
      Object.defineProperty(document, 'hasFocus', { value: () => value, configurable: true });
      dispatchEvent(new Event(value ? 'focus' : 'blur'));
    }, active);
    await focus(classic, false);

    const app = await classic.context().newPage();
    await app.route(portals.customers + '/app.js', route => route.fulfill({ contentType: 'text/javascript', body: scripts['app.js'] }));
    await app.route(portals.customers + '/sample-orders.js', route => route.fulfill({
      contentType: 'text/javascript',
      body: `
        import { createClient, mountBoard, alerts } from '/app.js';
        const client = createClient({ url: '${backend}', site: 'customers', clientId: 'portaqor', jobStorage: () => sessionStorage });
        const main = document.querySelector('main');
        main.replaceChildren();
        window.unmount = mountBoard(main, client, { caseId: '${caseId.toUpperCase()}', orderId: '${order}' }, alerts);
      `,
    }));
    const reads = new Set(), jobs = [], streams = [];
    app.on('request', request => {
      if (request.method() !== 'POST') return;
      const path = new URL(request.url()).pathname;
      if (path.includes('/operations/')) reads.add(path.split('/').pop());
      if (path.endsWith('/jobs/case.checklist')) jobs.push(path);
      if (path.endsWith('/events')) streams.push(request.postDataJSON().jobs ?? []);
    });
    await app.route(backend + '/**/operations/case.read', async route => {
      if (route.request().method() === 'POST') await gate.promise;
      await route.continue();
    });
    let quotes = 0;
    await app.route(backend + '/**/operations/order.price', async route => {
      if (route.request().method() === 'POST') {
        quotes++;
        await erp.promise;
      }
      await route.continue();
    });
    await app.goto(portals.customers + '/orders');
    await expect.poll(() => [...reads].sort()).toEqual(['case.comments', 'case.read', 'case.viewers', 'order.price']);
    await expect(board(app).getByText('Loading…')).toBeVisible();
    gate.resolve();
    await expect(board(app)).toContainText(title);
    await expect(board(app)).toContainText('Viewing now: 1');
    await expect(board(app)).toContainText('Loading ERP price');
    await expect(button(app, 'Post')).toBeEnabled();
    erp.resolve();
    await expect(board(app)).toContainText(/ERP price: [1-9]\d+/);
    await expect(board(app).getByText('Loading…')).toBeHidden();

    await button(app, 'Run checks').click();
    await expect.poll(() => streams.at(-1)).toHaveLength(1);
    const [job] = streams.at(-1);
    await expect(board(app)).toContainText(/Checks: (queued|running)/);
    streams.length = 0;
    await app.reload();
    await expect.poll(() => streams.at(-1)).toEqual([job]);
    await board(app).getByLabel('Comment').fill(note);
    await button(app, 'Post').click();
    for (const page of [app, classic]) await expect(board(page).getByRole('listitem').filter({ hasText: note })).toHaveCount(1);
    await button(app, 'Announce maintenance').click();
    for (const page of [app, classic]) await expect(board(page)).toContainText('Maintenance scheduled');
    const receipt = app.waitForResponse(response => response.url().endsWith('/notifications')
      && response.request().method() === 'POST' && response.request().postDataJSON().acknowledge?.length > 0);
    await button(app, 'Request review').click();
    await expect(board(app)).toContainText('Review requested');
    expect((await receipt).ok()).toBe(true);
    await expect(board(classic)).not.toContainText('Review requested');
    await focus(app, false);
    await focus(classic, true);
    await button(classic, 'Request review').click();
    await expect(board(classic)).toContainText('Review requested');
    await expect(board(app)).toContainText('Checks: succeeded', { timeout: 45_000 });
    expect(jobs).toHaveLength(1);
    expect(quotes).toBe(2); // One on each page load. Comments do not re-fetch the price.
    await app.evaluate(() => document.dispatchEvent(new Event('freeze')));
    await expect(board(app)).not.toContainText(title);
    await expect(board(app)).not.toContainText(note);
    await expect(board(app)).not.toContainText('ERP price:');
    await expect(board(app)).not.toContainText('Checks:');
    await expect(button(app, 'Post')).toBeDisabled();
    await app.evaluate(() => window.unmount());
    await expect(board(app)).toHaveCount(0);
    await app.close();
    await classic.close();
  } finally {
    gate.resolve();
    erp.resolve();
    const comments = await rows(`smp_comments?$select=smp_commentid&$filter=_smp_caseid_value eq ${caseId}`);
    await changeSet('main', [
      ...comments.map(row => ({ method: 'DELETE', path: `smp_comments(${row.smp_commentid})` })),
      { method: 'DELETE', path: `smp_cases(${caseId})` },
    ]);
  }
});

async function visit(open, contact, body) {
  // Use a real portal navigation for its session, origin and CSP, then mount only the example.
  const page = await open(null, '/SignIn?returnUrl=%2Forders');
  await page.route(portals.customers + '/sample-orders.js', route => route.fulfill({ contentType: 'text/javascript', body: '' }));
  await choose(page, contact);
  await page.waitForURL(/\/orders\/?$/);
  for (const [file, script] of Object.entries(scripts)) {
    await page.route(portals.customers + '/' + file, route => route.fulfill({ contentType: 'text/javascript', body: script }));
  }
  await page.setContent(body);
  return page;
}

test('the packaged Power Pages script and typed app share case changes and release form presence @every-browser', async ({ open }) => {
  const caseId = crypto.randomUUID();
  const number = unique(), title = 'Filter ' + number;
  await loadRows('smp_case', [{ smp_caseid: caseId, smp_number: number, smp_title: title, smp_accountid: accountId(2) }]);
  try {
    // The portal can supply uppercase GUIDs. Record subscriptions always use lowercase keys.
    const html = (await sample('case-form.html')).replace('https://api.example.com', backend).replaceAll('CASE_ID', caseId.toUpperCase());
    // A portal layout and a page can both include the same web file.
    const layout = '<script defer src="/case-form.js"></script>';
    const page = await visit(open, 'ada', html + layout);
    const app = await visit(open, 'bram', '<!doctype html><title>Typed app</title>' + layout);
    const saves = [], streams = [];
    let classicStreams = 0;
    page.on('request', request => {
      if (request.method() === 'POST' && request.url().endsWith('/operations/case.form.save')) saves.push(request);
      if (request.method() === 'POST' && request.url().endsWith('/events')) classicStreams++;
    });
    app.on('request', request => {
      if (request.method() === 'POST' && request.url().endsWith('/events')) streams.push(request.postDataJSON().scopes);
    });
    const toggle = page.locator('summary');
    const field = page.getByLabel('Title', { exact: true });
    const viewers = count => expect(async () => {
      await page.getByRole('button', { name: 'Reload' }).click();
      await expect(page.locator('[data-viewers]')).toHaveText('Viewing now: ' + count, { timeout: 2000 });
    }).toPass({ timeout: 30_000 });
    await toggle.click();
    await expect(field).toHaveValue(title);
    expect(classicStreams).toBe(1);
    // Two components on the same form share one subscription. Each receives one callback per message.
    await app.evaluate(async ({ backend, caseId }) => {
      const { createClient, mountCase } = await import('/app.js');
      // Reproduce a replay by delivering each real edit frame twice, including its original eventId.
      const request = window.fetch;
      window.replayed = 0;
      window.fetch = async (...args) => {
        const response = await request(...args);
        if (!response.headers.get('content-type')?.startsWith('text/event-stream')) return response;
        let pending = '';
        const stream = response.body.pipeThrough(new TextDecoderStream()).pipeThrough(new TransformStream({
          transform(chunk, controller) {
            const frames = (pending + chunk).split(/\r?\n\r?\n/);
            pending = frames.pop();
            for (const frame of frames) {
              controller.enqueue(frame + '\n\n');
              if (frame.includes('case.edited')) {
                window.replayed++;
                controller.enqueue(frame + '\n\n');
              }
            }
          },
        })).pipeThrough(new TextEncoderStream());
        return new Response(stream, { headers: response.headers });
      };
      const client = createClient({ url: backend, site: 'customers', clientId: 'portaqor' });
      window.panels = Array.from({ length: 2 }, () => {
        const panel = { notices: [] };
        panel.view = mountCase(client, caseId.toUpperCase(), {
          render: data => { panel.data = data; },
          edited: count => panel.notices.push(count),
          refreshFailed: error => { throw error; },
          unavailable: () => { panel.data = null; },
        });
        return panel;
      });
    }, { backend, caseId });
    const state = () => app.evaluate(() => window.panels.map(p => [p.data?.title, p.data?.viewers, p.notices]));
    // Presence is a snapshot. Wait for leases from both hosts before sending an edit.
    await expect.poll(async () => {
      await app.evaluate(() => window.panels.forEach(p => p.view.refresh()));
      return state();
    }, { intervals: [500, 1000, 2000] }).toEqual([[title, 2, []], [title, 2, []]]);
    expect(streams).toEqual([[{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }]]);
    const submitTwice = async value => {
      await field.fill(value);
      await page.locator('form').evaluate(form => { form.requestSubmit(); form.requestSubmit(); });
      await expect(page.getByRole('status')).toHaveText('Saved.');
    };
    await submitTwice(title + ' A');
    await expect.poll(state).toEqual([[title + ' A', 2, [2]], [title + ' A', 2, [2]]]);
    await expect(page.locator('[data-edited]')).toHaveText('Case edited with 2 viewing.');
    expect(saves).toHaveLength(1);
    await app.evaluate(() => window.panels[0].view.close());
    // Reopening must not leave the old submit handler attached.
    await toggle.click();
    await expect(field).toHaveValue('');
    await toggle.click();
    await expect(field).toHaveValue(title + ' A');
    await viewers(2);
    await submitTwice(title + ' B');
    await expect.poll(state).toEqual([[title + ' A', 2, [2]], [title + ' B', 2, [2, 2]]]);
    expect(await app.evaluate(() => window.replayed)).toBeGreaterThanOrEqual(2);
    expect(saves).toHaveLength(2);
    expect(saves[0].headers()['idempotency-key']).toBeTruthy();
    expect(saves[1].headers()['idempotency-key']).not.toEqual(saves[0].headers()['idempotency-key']);
    await app.evaluate(() => window.panels[1].view.close());
    await viewers(1);
    const [saved] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${caseId}`);
    expect(saved.smp_title).toBe(title + ' B');
    await page.close();
    await app.close();
  } finally {
    await changeSet('main', [{ method: 'DELETE', path: `smp_cases(${caseId})` }]);
  }
});

test('a typed save reaches a dirty Power Pages form even when its first refresh fails', async ({ open }) => {
  const caseId = crypto.randomUUID();
  const number = unique(), title = 'Draft ' + number;
  await loadRows('smp_case', [{ smp_caseid: caseId, smp_number: number, smp_title: title, smp_accountid: accountId(2) }]);
  try {
    const html = (await sample('case-form.html')).replace('https://api.example.com', backend).replaceAll('CASE_ID', caseId);
    const page = await visit(open, 'bram', html);
    const app = await visit(open, 'ada', '<!doctype html><title>Typed app</title>');
    const field = page.getByLabel('Title', { exact: true });
    const status = page.getByRole('status');
    await page.locator('summary').click();
    await expect(field).toHaveValue(title);
    await field.fill('Unsaved draft');
    let outage = true, saves = 0;
    await page.route(backend + '/**/operations/case.viewers', route => {
      if (!outage || route.request().method() !== 'POST') return route.continue();
      return route.fulfill({
        status: 503, json: { code: 'unavailable' },
        headers: { 'access-control-allow-origin': portals.customers, 'access-control-expose-headers': 'Retry-After', 'retry-after': '60' },
      });
    });
    app.on('request', request => {
      if (request.method() === 'POST' && request.url().endsWith('/operations/case.form.save')) saves++;
    });
    const shared = await app.evaluate(async ({ backend, caseId }) => {
      const { createClient, mountCase } = await import('/app.js');
      const client = createClient({ url: backend, site: 'customers', clientId: 'portaqor' });
      const { promise, resolve, reject } = Promise.withResolvers();
      const view = mountCase(client, caseId, { render: resolve, edited() {}, refreshFailed: reject, unavailable: reject });
      try {
        const { version, description } = await promise;
        const save = () => view.save({ title: 'Updated remotely', description }, version);
        const first = save(), second = save();
        await Promise.all([first, second]);
        return first === second;
      } finally {
        view.close();
        client.close();
      }
    }, { backend, caseId });
    expect(shared).toBe(true);
    expect(saves).toBe(1);
    await expect(status).toContainText('Could not refresh');
    await expect(field).toHaveValue('Unsaved draft');
    outage = false;
    await page.getByRole('button', { name: 'Retry' }).click();
    await expect(status).toContainText('Case changed');
    await expect(field).toHaveValue('Unsaved draft');
    await page.getByRole('button', { name: 'Reload' }).click();
    await expect(field).toHaveValue('Updated remotely');
    await field.fill('Private draft');
    await page.route(backend + '/**/operations/case.form.save', route => {
      if (route.request().method() !== 'POST') return route.continue();
      return route.fulfill({
        status: 403, json: { code: 'denied' },
        headers: { 'access-control-allow-origin': portals.customers },
      });
    });
    await page.getByRole('button', { name: 'Save' }).click();
    await expect(status).toContainText('Session or access ended');
    await expect(field).toHaveValue('');
    await expect(field).toBeDisabled();
    // The typed form must also notify its owner that the edit session ended, and still reject the save.
    const refused = await page.evaluate(async ({ backend, caseId }) => {
      const { createClient, mountCase } = await import('/app.js');
      const client = createClient({ url: backend, site: 'customers', clientId: 'portaqor' });
      const loaded = Promise.withResolvers();
      let ended = 0;
      const view = mountCase(client, caseId, {
        render: loaded.resolve, edited() {}, refreshFailed: loaded.reject,
        unavailable() { ended++; loaded.reject(new Error('Case unavailable')); },
      });
      try {
        const row = await loaded.promise;
        const code = await view.save(row, row.version).catch(error => error.code);
        return { code, ended, closed: view.signal.aborted };
      } finally {
        view.close();
        client.close();
      }
    }, { backend, caseId });
    expect(refused).toEqual({ code: 'denied', ended: 1, closed: true });
    await page.close();
    await app.close();
  } finally {
    await changeSet('main', [{ method: 'DELETE', path: `smp_cases(${caseId})` }]);
  }
});

test('a frozen form hides its draft until a fresh read and discards it on a concurrent account switch', async ({ open }) => {
  const caseId = crypto.randomUUID();
  const number = unique(), title = 'Paused ' + number;
  await loadRows('smp_case', [{ smp_caseid: caseId, smp_number: number, smp_title: title, smp_accountid: accountId(2) }]);
  const gate = Promise.withResolvers();
  try {
    const html = (await sample('case-form.html')).replace('https://api.example.com', backend).replaceAll('CASE_ID', caseId);
    const page = await visit(open, 'ada', html);
    const field = page.getByLabel('Title', { exact: true });
    const description = page.getByLabel('Description');
    const status = page.getByRole('status');
    let saves = 0;
    page.on('request', request => {
      if (request.method() === 'POST' && request.url().endsWith('/operations/case.form.save')) saves++;
    });
    await page.locator('summary').click();
    await expect(field).toHaveValue(title);
    await page.evaluate(async ({ backend, caseId }) => {
      const { createClient, mountCase } = await import('/app.js');
      const client = createClient({ url: backend, site: 'customers', clientId: 'portaqor' });
      window.editor = mountCase(client, caseId, {
        render: row => { window.current = row.title; window.version = row.version; },
        edited() {},
        paused: () => { window.current = 'paused'; },
        refreshFailed: () => { window.current = 'retry'; },
        unavailable: () => { window.current = 'ended'; window.version = undefined; },
      });
    }, { backend, caseId });
    const typed = () => page.evaluate(() => window.current);
    await expect.poll(typed).toBe(title);
    await field.fill('Private title');
    await description.fill('Private description');
    const hidden = async () => {
      await expect(field).toHaveValue('');
      await expect(description).toHaveValue('');
      await expect(field).toBeDisabled();
      await expect(page.locator('[data-viewers]')).toBeEmpty();
      await expect(page.locator('[data-edited]')).toBeEmpty();
    };
    let outage;
    await page.route(backend + '/**/operations/case.read', route => {
      if (!outage || route.request().method() !== 'POST') return route.continue();
      if (outage === 204) return route.fulfill({ status: 204, headers: { 'access-control-allow-origin': portals.customers } });
      return route.fulfill({
        status: 503, json: { code: 'unavailable' },
        headers: { 'access-control-allow-origin': portals.customers, 'access-control-expose-headers': 'Retry-After', 'retry-after': '60' },
      });
    });
    // Keep the draft hidden after a temporary failure or a completed request without a retained row.
    for (outage of [503, 204]) {
      await page.evaluate(() => document.dispatchEvent(new Event('freeze')));
      await hidden();
      expect(await typed()).toBe('paused');
      expect(await page.evaluate(() => window.editor.save({ title: 'Forbidden', description: '' }, window.version)
        .catch(error => error.message))).toBe('Wait for a fresh case before saving.');
      await page.evaluate(() => document.dispatchEvent(new Event('resume')));
      await expect.poll(typed).toBe('retry');
      await expect(status).toHaveText('Could not refresh. Retry to check access.');
      await hidden();
    }
    outage = undefined;
    await page.getByRole('button', { name: 'Retry' }).click();
    await page.evaluate(() => window.editor.refresh());
    await expect.poll(typed).toBe(title);
    await expect(field).toHaveValue('Private title');
    await expect(description).toHaveValue('Private description');
    await expect(field).toBeEnabled();

    // Both clients must hide the old account's data as soon as the other tab's hint arrives.
    const other = await open(null, '/status', { context: page.context() });
    await page.route(portals.customers + '/_services/auth/token', async route => {
      await gate.promise;
      await route.continue();
    });
    await other.getByRole('link', { name: 'Sign out' }).click();
    await signIn(other, 'bram');
    await expect.poll(typed).toBe('paused');
    await hidden();
    gate.resolve();
    await expect.poll(typed).toBe('ended');
    expect(await page.evaluate(() => window.editor.signal.aborted)).toBe(true);
    await expect(status).toContainText('Session or access ended');
    await page.locator('summary').click();
    await page.locator('summary').click();
    await hidden();
    await expect(status).toContainText('Session or access ended');
    expect(saves).toBe(0);
    await page.close();
  } finally {
    gate.resolve();
    await changeSet('main', [{ method: 'DELETE', path: `smp_cases(${caseId})` }]);
  }
});

test('Chromium and Firefox share one active review recipient and the survivor takes over', async ({ open, playwright, connectOptions }) => {
  const caseId = crypto.randomUUID(), number = unique(), title = 'Review ' + number;
  const body = (await sample('case-board.html')).replace('https://api.example.com', backend)
    .replace('CASE_ID', caseId).replace('ORDER_ID', orderId(1))
    .replace('data-api=', 'data-browser-alerts data-api=')
    .replace('<script defer src="/case-board.js"', '<script defer src="/portaqor-browser.classic.js"></script><script defer src="/case-board.js"');
  // The runner's Playwright server lives on the same Docker network as both sample hosts and the portal.
  const firefox = connectOptions ? await playwright.firefox.connect(connectOptions.wsEndpoint) : await playwright.firefox.launch();
  const checks = new Set(), receipts = [], errors = [];
  const board = page => page.locator('portaqor-case-board');
  const request = page => board(page).getByRole('button', { name: 'Request review' }).click();
  const visitBoard = context => visit(async (person, address) => {
    const page = await open(person, address, { context });
    page.on('pageerror', error => errors.push(error.message));
    page.on('response', response => {
      if (!response.ok() || response.request().method() !== 'POST' || !response.url().endsWith('/notifications')) return;
      const { subscriptions, acknowledge } = response.request().postDataJSON();
      if (subscriptions?.some(item => item.type === 'board.review' && item.key === caseId)) checks.add(page);
      if (acknowledge?.length) receipts.push(page);
    });
    return page;
  }, 'ada', body);
  try {
    await loadRows('smp_case', [{ smp_caseid: caseId, smp_number: number, smp_title: title, smp_accountid: accountId(2) }]);
    const pages = [await visitBoard(), await visitBoard(await firefox.newContext())];
    for (const page of pages) {
      await expect(board(page)).toContainText(title);
      expect(await page.evaluate(() => document.hasFocus() && document.visibilityState === 'visible')).toBe(true);
    }
    await expect.poll(() => checks.size).toBe(2);
    checks.clear();
    await request(pages[0]);
    await expect.poll(() => checks.size).toBe(2);
    await expect.poll(() => receipts.length).toBe(1);
    const [winner] = receipts, survivor = pages.find(page => page !== winner);
    await expect(board(winner)).toContainText('Review requested');
    await expect(board(survivor)).not.toContainText('Review requested');

    await winner.close();
    await request(survivor);
    await expect(board(survivor)).toContainText('Review requested');
    await expect.poll(() => receipts.length).toBe(2);
    expect(receipts[1] === survivor).toBe(true);
    await survivor.close();
    expect(errors).toEqual([]);
  } finally {
    await firefox.close();
    await changeSet('main', [{ method: 'DELETE', path: `smp_cases(${caseId})` }]);
  }
});
