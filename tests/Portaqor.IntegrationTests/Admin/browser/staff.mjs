// Runs one check of StaffBrowserTests in Chromium or WebKit: node staff.mjs <check> <world as JSON>. A failed assertion ends the process with an error.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { highContrast, reflow, scanWidths, skipNavigation, tab, widths } from '../../../browser/reflow.mjs';
import { chromium, webkit } from 'playwright-core';

const [check, json] = process.argv.slice(2);
const world = JSON.parse(json);
const browser = check === 'webkit' ? await webkit.launch() : await chromium.launch({ args: ['--host-resolver-rules=MAP * host.docker.internal'] });

/** A browser of one person. It collects everything that must never happen. */
const open = async options => {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, locale: 'en-GB', timezoneId: 'Asia/Tokyo', viewport: { width: 1280, height: 900 }, ...options });
  const page = await context.newPage();
  const problems = [];
  const bodies = [];
  page.on('console', message => { if (['error', 'warning'].includes(message.type())) problems.push(message.text()); });
  page.on('pageerror', error => problems.push(String(error)));
  page.on('dialog', async dialog => { problems.push(`Dialog: ${dialog.message()}`); await dialog.dismiss(); });
  page.on('request', request => { if (!request.url().startsWith(world.staff) && !request.url().startsWith(world.login)) problems.push(`Foreign request: ${request.url()}`); });
  page.on('response', response => bodies.push(response.text().catch(() => '')));
  const visit = async (address, status = 200) => {
    const response = await page.goto(new URL(address, world.staff).href);
    assert.equal(response.status(), status, address);
  };
  return { context, page, problems, bodies, visit };
};

const rows = (page, table) => page.getByRole('table', { name: table }).getByRole('row');

// WebKit can return from the submit click while the previous list is still on screen.
const filterByJob = async (page, id) => {
  await page.getByLabel('Job ID').fill(id);
  await page.getByRole('button', { name: 'Show results', exact: true }).click();
  await page.waitForURL(url => url.pathname === '/admin/jobs' && url.searchParams.get('job') === id);
  assert.equal(await rows(page, 'Jobs').count(), 2);
  assert.equal(await page.getByRole('link', { name: 'import' }).getAttribute('href'), `/admin/jobs/${id}`);
};

const checks = {
  /** Every page in both colours, wide and narrow. The screenshots are for people. */
  async look() {
    // Without motion: a colour that is still changing into the other theme would be measured for the scan.
    const { page, problems, visit } = await open({ reducedMotion: 'reduce' });
    const axe = await readFile('/axe/axe.min.js', 'utf8').catch(error => { if (error.code !== 'ENOENT') throw error; });
    const wrong = [];
    const pages = {
      ...world.pages,
      succeeded: `/admin/jobs/${world.succeeded}`, running: `/admin/jobs/${world.running}`, activity: `/admin/audit?job=${world.failed}`,
      'webhook-failure': `/admin/jobs/${world.sending}`, 'contact-filter': '/admin/jobs',
      question: `/admin/jobs/${world.queued}`, wrong: '/admin/jobs?contact=x', empty: '/admin/jobs?type=nothing', unknown: '/admin/nothing', 'signed-out': '/admin/signed-out',
    };
    for (const [name, address] of Object.entries(pages)) {
      await visit(address, name === 'unknown' ? 404 : 200);
      if (name === 'contact-filter') await page.getByLabel('Contact ID').fill(world.contact);
      if (name === 'job') assert.match(await page.locator('.note.bad:has(+ .job-actions)').innerText(), /Row 12 is broken/);
      if (name === 'webhook-failure') assert.match(await page.locator('.note.bad:has(+ .job-actions)').innerText(), /503\s*Service unavailable/);
      if (name === 'question') await page.getByRole('button', { name: 'Cancel job' }).click();
      // Evaluate the scan from the test runner. Leave the staff content security policy in force.
      if (axe) await page.evaluate(`${axe}\n;undefined`);
      for (const colorScheme of ['light', 'dark'])
        for (const width of widths) {
          await page.emulateMedia({ colorScheme });
          await page.setViewportSize({ width, height: 900 });
          if (name === 'reference-request' || name === 'problems') {
            const lines = await page.getByText('Authorization:', { exact: true }).evaluate(label => {
              const range = document.createRange();
              range.selectNodeContents(label);
              return range.getClientRects().length;
            });
            assert.equal(lines, 1, `Authorization should fit on one line in ${name} at ${width} px.`);
          }
          if (name === 'activity' || name === 'contact-filter') {
            const id = name === 'activity' ? page.getByLabel('Job ID') : page.getByLabel('Contact ID');
            await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
            assert.ok(await id.evaluate(input => {
              const preview = input.nextElementSibling;
              return input.scrollWidth <= input.clientWidth || (preview.textContent === input.value &&
                preview.offsetHeight > 0 && preview.scrollWidth <= preview.clientWidth);
            }), `The complete ID should be readable for ${name} at ${width} px.`);
          }
          const problem = await page.evaluate(reflow);
          if (problem) wrong.push(`${name} ${colorScheme} ${width}: ${problem}`);
          await page.screenshot({ path: `/shots/${name}-${colorScheme}-${width}.png`, fullPage: true });
          if (name === 'overview' && width === 320) {
            const menu = page.getByRole('button', { name: 'Menu' });
            await menu.press('Enter');
            await page.getByRole('navigation', { name: 'Main' }).waitFor();
            assert.equal(await page.evaluate(reflow), undefined);
            await page.screenshot({ path: `/shots/menu-${colorScheme}-${width}.png` });
            await menu.press('Escape');
          }
          if (!axe || !scanWidths.has(width)) continue;
          const { violations } = await page.evaluate(() => globalThis.axe.run(document, { runOnly: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'] }));
          for (const { id, nodes } of violations) wrong.push(`axe ${name} ${colorScheme} ${width}: ${id} ${nodes.slice(0, 2).map(node => node.html.slice(0, 160) + ' ' + node.failureSummary.replaceAll('\n', ' ')).join(' / ')}`);
        }
      if (name === 'overview') {
        const history = page.getByRole('region', { name: 'Request history' });
        await history.getByText('Minute breakdown', { exact: true }).press('Enter');
        const minutes = history.getByRole('listitem');
        assert.equal(await minutes.count(), 30);
        assert.ok(await minutes.filter({ hasText: /[1-9] 5xx/ }).first().isVisible());
        assert.equal(await page.evaluate(reflow), undefined);
      }
    }
    await visit('/admin/reference');
    await highContrast(page);
    await skipNavigation(page);
    await tab(page, page.getByRole('textbox', { name: 'Reference number' }));
    await page.screenshot({ path: '/shots/reference-forced-320.png' });
    await page.emulateMedia({ forcedColors: 'none' });
    await visit(`/admin/jobs/${world.queued}`);
    await highContrast(page);
    const cancel = page.getByRole('button', { name: 'Cancel job' });
    await cancel.press('Enter');
    const dialog = page.getByRole('dialog');
    await dialog.waitFor();
    assert.equal(await page.evaluate(reflow), undefined);
    await tab(page, dialog.getByRole('button', { name: 'Go back' }));
    await tab(page, dialog.getByRole('button', { name: 'Confirm' }));
    await page.screenshot({ path: '/shots/question-forced-320.png' });
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden' });
    assert.ok(await cancel.evaluate(element => element.matches(':focus-visible')));
    // The browser reports the unknown address itself.
    assert.deepEqual([...wrong, ...new Set(problems.filter(text => !text.includes('status of 404')))], []);
  },

  /** From the number that a visitor reads out, and from a contact, to everything about it. */
  async find() {
    const { page, problems, visit } = await open();
    await page.setViewportSize({ width: 360, height: 740 });
    await visit('/admin');
    const menu = page.locator('#menu');
    const main = page.getByRole('navigation', { name: 'Main' });
    assert.ok(await menu.isVisible());
    assert.equal(await main.isVisible(), false);
    await menu.press('Enter');
    assert.equal(await menu.getAttribute('aria-expanded'), 'true');
    const find = main.getByRole('link', { name: 'Find a reference' });
    await find.press('Escape');
    assert.equal(await menu.getAttribute('aria-expanded'), 'false');
    assert.ok(await menu.evaluate(e => e === document.activeElement));
    await menu.press('Space');
    await find.press('Enter');
    await page.waitForURL('**/admin/reference');
    assert.equal(await main.isVisible(), false);
    await menu.press('Enter');
    assert.equal(await find.getAttribute('aria-current'), 'page');
    await menu.press('Escape');
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.getByRole('textbox', { name: 'Reference number' }).fill(' den1ed01');
    await page.keyboard.press('Enter');
    await page.getByRole('heading', { level: 1, name: 'Reference DEN1-ED01' }).waitFor();
    await page.getByRole('navigation', { name: 'On this page' }).getByRole('link', { name: 'Log' }).click();
    assert.equal(new URL(page.url()).hash, '#log');
    assert.match(await rows(page, 'Denied and failed requests').nth(1).innerText(), /No permission reaches this record/);
    assert.match(await rows(page, 'Log entries').nth(1).innerText(), /Denied: the case belongs to another account/);
    assert.equal(await page.getByRole('link', { name: 'Open in the telemetry system' }).first().getAttribute('href'), `https://telemetry.example.test/trace/${world.trace}?ref=DEN1-ED01`);

    await visit('/admin/audit');
    const all = await rows(page, 'Audit entries').count();
    const contact = page.getByLabel('Contact ID');
    await contact.fill(world.contact);
    assert.equal(await page.locator('#f-contact + .id-preview').innerText(), world.contact);
    await contact.fill('');
    assert.equal(await page.locator('#f-contact + .id-preview').textContent(), '');
    await contact.fill(world.contact);
    await page.getByLabel('Operation', { exact: true }).fill('operation case.update');
    await page.getByLabel('Reference').fill('AVD1-T001');
    await contact.press('Enter');
    await page.waitForURL(/operation=/);
    assert.equal(await rows(page, 'Audit entries').count(), 2);
    assert.match(await rows(page, 'Audit entries').nth(1).innerText(), /Priority raised/);
    assert.ok(all > 2);
    await page.getByRole('link', { name: 'Clear' }).click();
    await page.getByLabel('Contact ID').fill('somebody');
    await page.getByRole('button', { name: 'Show' }).click();
    // The message belongs to the field, so a screen reader says it there.
    const field = page.getByLabel('Contact ID');
    assert.equal(await field.getAttribute('aria-invalid'), 'true');
    assert.match(await page.locator(`#${await field.getAttribute('aria-describedby')}`).innerText(), /Enter the whole ID/);
    assert.equal(await field.evaluate(e => e === document.activeElement), true);
    assert.equal(await page.locator('main table, main .empty').count(), 0, 'An invalid filter is not an empty result.');
    assert.deepEqual(problems, []);
  },

  /** Read the dashboard on a narrow screen while another tab works on a job. */
  async dashboard() {
    const { context, page, problems, visit } = await open({ viewport: { width: 360, height: 740 } });
    await page.clock.install();
    // Refresh only the filters the server actually applied. Ignore unrelated query values.
    await visit('/admin?site=customers&extra=ignore&environment=main');
    const filtered = page.waitForRequest(request => request.headers()['x-portaqor-staff'] === '1');
    await page.getByRole('button', { name: 'Refresh now' }).press('Enter');
    assert.equal((await filtered).url(), new URL('/admin?environment=main&site=customers', world.staff).href);
    await page.locator('#update-state').filter({ hasText: 'Live' }).waitFor();
    await visit('/admin?site=customers');
    const state = page.locator('#update-state');
    const queued = page.locator('#queued');
    const reads = [];
    page.on('request', request => {
      if (request.headers()['x-portaqor-staff'] === '1') reads.push(request.url());
    });
    assert.match(await state.innerText(), /Live/);
    assert.equal(await queued.innerText(), '1');
    await highContrast(page);
    await page.getByRole('button', { name: 'Pause updates' }).press('Enter');
    assert.equal(await state.innerText(), 'Paused');
    await page.clock.fastForward(30_000);
    assert.deepEqual(reads, []);

    const other = await context.newPage();
    await other.setViewportSize({ width: 1280, height: 900 });
    await other.goto(`${world.staff}/admin/jobs/${world.queued}`);
    await other.getByRole('button', { name: 'Cancel job' }).click();
    await other.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
    await other.getByRole('status').filter({ hasText: 'The job is cancelled.' }).waitFor();
    assert.equal(await queued.innerText(), '1');
    const resumed = page.waitForResponse(response => response.request().headers()['x-portaqor-staff'] === '1');
    await page.getByRole('button', { name: 'Resume updates' }).press('Enter');
    assert.equal((await resumed).status(), 200);
    assert.deepEqual(reads, [page.url()]);
    // The initial refresh may still have the cached queue. A scheduled update must pick up the cancellation.
    await queued.filter({ hasText: /^0$/ }).waitFor();
    assert.equal(await page.evaluate(reflow), undefined);
    assert.equal(new URL(page.url()).search, '?site=customers');

    // Keep the last snapshot on a failed refresh. Resuming must wait for a usable response.
    const refresh = page.getByRole('button', { name: 'Refresh now' });
    await page.route(page.url(), route => route.fulfill({ contentType: 'text/html', body: '<p>Unavailable</p>' }), { times: 1 });
    await refresh.press('Enter');
    await state.filter({ hasText: 'Stale' }).waitFor();
    assert.equal(await queued.innerText(), '0');
    await page.getByRole('button', { name: 'Pause updates' }).press('Enter');
    const held = Promise.withResolvers();
    await page.route(page.url(), route => { held.resolve(route); }, { times: 1 });
    await page.getByRole('button', { name: 'Resume updates' }).press('Enter');
    const request = await held.promise;
    assert.equal(await state.innerText(), 'Updating');
    assert.equal(await page.locator('#dashboard.live').count(), 0);
    const breakdown = page.getByText('Minute breakdown', { exact: true });
    await breakdown.press('Enter');
    await request.continue();
    await state.filter({ hasText: 'On hold' }).waitFor();
    assert.ok(await page.locator('#dashboard details[open]').isVisible());
    await breakdown.press('Enter');
    await refresh.press('Enter');
    await state.filter({ hasText: 'Live' }).waitFor();

    const running = page.getByRole('link', { name: 'Running jobs' });
    await running.focus();
    const count = reads.length;
    await page.clock.fastForward(10_000);
    assert.equal(await state.innerText(), 'On hold');
    assert.equal(reads.length, count);
    assert.ok(await running.evaluate(element => element === document.activeElement));
    await other.getByRole('button', { name: 'Sign out' }).click();
    await other.getByRole('heading', { name: 'Signed out' }).waitFor();
    const last = Promise.withResolvers();
    await page.route(page.url(), route => { last.resolve(route); }, { times: 1 });
    await refresh.press('Enter');
    const finalRequest = await last.promise;
    const progress = await state.innerText();
    await finalRequest.continue();
    await state.filter({ hasText: 'Session ended' }).waitFor();
    const focus = await page.evaluate(() => document.activeElement.id);
    assert.deepEqual({ progress, focus }, { progress: 'Updating', focus: 'sign-in-again' });
    assert.equal(await page.locator('#dashboard').textContent(), '');
    assert.ok(await page.locator('#sign-in-again').isVisible());
    assert.equal(await page.locator('#sign-in-again').getAttribute('href'), '/admin?site=customers');
    assert.equal(await page.locator('.account').count(), 0);
    await page.clock.fastForward(30_000);
    assert.equal(reads.length, count + 1);
    assert.deepEqual(problems.filter(text => !text.includes('status of 401')), []);
  },

  /** What runs, what waits and what does not answer. */
  async see() {
    const { page, problems, visit } = await open();
    await visit('/admin');
    const text = await page.getByRole('main').innerText();
    assert.equal(await page.locator('#zone').innerText(), 'Asia/Tokyo');
    assert.equal(await page.locator('#notices').evaluate(title => getComputedStyle(title).marginTop), '0px');
    for (const part of ['PostgreSQL', 'Dataverse', 'worker-1', 'Paused receivers']) assert.ok(text.includes(part), part);
    const worker = rows(page, 'Processes of this service').filter({ hasText: 'worker-1' });
    assert.match(await worker.locator('.service-state').first().innerText(), /Dataverse\s+Unavailable/);
    const limits = worker.locator('.limits').filter({ hasText: 'main, jobs' });
    assert.match(await limits.innerText(), /Remaining requests\s*5,312/);
    assert.match(await limits.innerText(), /Limit\s*52/);
    assert.match(await limits.innerText(), /Running\s*7/);
    await page.getByRole('link', { name: 'Running jobs' }).click();
    assert.equal(await rows(page, 'Jobs').count(), 2);
    assert.match(await rows(page, 'Jobs').nth(1).innerText(), /First started/);
    await page.getByRole('link', { name: 'import' }).click();
    assert.match(await page.getByRole('main').innerText(), /worker-1/);
    assert.match(await page.getByRole('main').innerText(), /Worker lease until/);
    assert.equal(await page.getByRole('button', { name: 'Cancel job' }).count(), 0);
    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Jobs' }).click();
    await filterByJob(page, world.failed);
    assert.match(await rows(page, 'Jobs').nth(1).innerText(), /FA1K-ED01/);
    await page.getByRole('link', { name: 'Clear' }).click();
    assert.match(await page.getByRole('main').innerText(), /Row 12|Reading rows/);
    await page.getByLabel('State').selectOption('failed');
    await page.getByRole('button', { name: 'Show' }).click();
    await page.waitForURL(/state=failed/);
    assert.equal(await rows(page, 'Jobs').count(), 3);
    await page.getByRole('link', { name: 'import' }).first().click();
    assert.match(await page.getByRole('heading', { level: 1 }).innerText(), /Job import/);
    assert.match(await rows(page, 'What happened, the newest first').nth(1).innerText(), /Failed/);

    // Local time to read, UTC to compare.
    await page.waitForLoadState();
    const time = page.locator('time').first();
    const { dateTime, title, shown } = await time.evaluate(e => ({ dateTime: e.dateTime, title: e.title, shown: e.textContent }));
    const local = style => new Intl.DateTimeFormat('en-GB', { ...style, timeZone: 'Asia/Tokyo' }).format(new Date(dateTime));
    assert.equal(shown.replaceAll('\u00a0', ' '), `${local({ dateStyle: 'medium' })} ${local({ timeStyle: 'medium' })}`);
    assert.equal(title, `${dateTime.slice(0, 10)} ${dateTime.slice(11, 19)} UTC`);

    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Webhooks' }).click();
    const jumps = page.getByRole('navigation', { name: 'On this page' });
    assert.ok(await jumps.getByRole('link', { name: 'Pending 0' }).isVisible());
    await jumps.getByRole('link', { name: 'All messages' }).press('Enter');
    assert.equal(new URL(page.url()).hash, '#all');
    await page.getByLabel('Contact ID').fill(world.contact);
    await page.getByLabel('Contact ID').press('Enter');
    await page.waitForURL(url => url.searchParams.get('contact') === world.contact && url.hash === '#all');
    assert.match(await rows(page, 'Messages to other systems').nth(1).innerText(), /503/);
    await page.getByRole('link', { name: 'order.changed' }).click();
    await page.getByRole('link', { name: 'Review this delivery' }).press('Enter');
    assert.equal(new URL(page.url()).hash, '#sending');
    assert.match(await rows(page, 'Messages to other systems').nth(1).innerText(), /Attempt 10/);
    assert.equal(await page.getByRole('button', { name: 'Send again' }).count(), 0);
    assert.doesNotMatch(await page.locator('.note.warn').innerText(), /Send again/);
    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Incoming events' }).click();
    assert.match(await page.getByRole('main').innerText(), /evt-1/);
    assert.deepEqual(problems, []);

    // A viewer without scripts can still search, and knows why sign-out is disabled.
    const plain = await open({ javaScriptEnabled: false, viewport: { width: 320, height: 740 } });
    await plain.visit('/admin/jobs');
    assert.ok(await plain.page.getByRole('button', { name: 'Sign out' }).isDisabled());
    const notice = await plain.page.getByRole('main').locator('.note.warn').innerText();
    assert.match(notice, /Enable JavaScript to sign out/);
    assert.doesNotMatch(notice, /make changes/);
    await filterByJob(plain.page, world.failed);
    assert.match(await rows(plain.page, 'Jobs').nth(1).innerText(), /FA1K-ED01/);
    assert.deepEqual(plain.problems, []);
  },

  /** The HTTP loopback sample cannot carry secure staff cookies in WebKit. This host and identity provider use HTTPS. */
  async webkit() {
    const { page, problems, visit } = await open({ viewport: { width: 390, height: 844 } });
    await visit('/admin/jobs');
    await filterByJob(page, world.succeeded);
    await page.getByRole('link', { name: 'import' }).click();
    await page.getByRole('button', { name: 'Resubmit as new job' }).click();
    await page.getByRole('dialog', { name: /duplicate changes/ }).getByRole('button', { name: 'Confirm' }).click();
    await page.getByRole('status').filter({ hasText: 'A new job was queued' }).waitFor();
    assert.match(await page.getByRole('main').innerText(), /Queued/);
    assert.ok(await page.getByRole('link', { name: world.succeeded }).isVisible());
    await page.getByRole('link', { name: 'Job audit' }).click();
    assert.match(await rows(page, 'Audit entries').nth(1).innerText(), /staff job.resubmit/);
    assert.deepEqual(problems, []);
  },

  /** Where the clocks go back at 03:00 on 25 October 2026. */
  async time() {
    const { page, problems, visit } = await open({ timezoneId: 'Europe/Warsaw' });
    await visit('/admin/audit?from=2026-10-24T20:00Z&to=2026-10-25T03:00Z');
    const times = await rows(page, 'Audit entries').locator('time').evaluateAll(all => all.map(e => [e.dateTime, e.textContent.replaceAll('\u00a0', ' ')]));
    assert.deepEqual(times, [
      ['2026-10-25T02:30:00.000Z', '25 Oct 2026 03:30:00'],
      ['2026-10-25T01:30:00.000Z', '25 Oct 2026 02:30:00 GMT+1'],
      ['2026-10-25T00:30:00.000Z', '25 Oct 2026 02:30:00 GMT+2'],
      ['2026-10-24T23:30:00.000Z', '25 Oct 2026 01:30:00'],
    ]);
    // Local in the fields, UTC in the address, and nothing moves when only one of them is changed.
    const [from, to] = [page.getByLabel('From', { exact: true }), page.getByLabel('To', { exact: true })];
    assert.equal(await from.inputValue(), '2026-10-24T22:00');
    assert.equal(await to.inputValue(), '2026-10-25T04:00');
    await to.fill('2026-10-25T01:45');
    await page.getByRole('button', { name: 'Show results' }).click();
    await page.waitForURL(/to=2026-10-24T23%3A45/);
    assert.equal(new URL(page.url()).searchParams.get('from'), '2026-10-24T20:00Z');
    assert.equal(new URL(page.url()).searchParams.get('to'), '2026-10-24T23:45:00.000Z');
    assert.equal(await rows(page, 'Audit entries').locator('time').count(), 1);
    const plain = await open({ javaScriptEnabled: false, storageState: await page.context().storageState() });
    await plain.visit('/admin/audit?from=2026-10-25T01:00&to=2026-10-25T02:00');
    assert.equal(await plain.page.getByLabel('From (UTC)').inputValue(), '2026-10-25T01:00');
    assert.deepEqual(await rows(plain.page, 'Audit entries').locator('time').allInnerTexts(), ['2026-10-25 01:30:00 UTC']);
    await plain.context.close();
    assert.deepEqual(problems, []);
  },

  /** Only with the keyboard: a question first, then the change, then a message, and nothing happens after "Go back". */
  async change() {
    const { page, problems, visit } = await open();
    const changes = [];
    page.on('request', request => { if (request.method() !== 'GET') changes.push(new URL(request.url()).pathname); });
    await visit('/admin');
    const offline = await open({ javaScriptEnabled: false, storageState: await page.context().storageState(), viewport: { width: 360, height: 750 } });
    await offline.visit('/admin/logging');
    const logging = offline.page.locator('form[data-post]');
    assert.equal(await logging.getAttribute('method'), 'post', 'No form values in the URL when scripts are unavailable.');
    assert.equal(await logging.getByRole('button').isDisabled(), true);
    assert.ok(await offline.page.getByRole('navigation', { name: 'Main' }).isVisible());
    await offline.page.getByRole('link', { name: 'Find a reference' }).click();
    assert.equal(new URL(offline.page.url()).pathname, '/admin/reference');
    assert.deepEqual(offline.problems, []);
    await offline.visit('/admin/jobs?contact=partial');
    assert.equal(await offline.page.getByLabel('Contact ID').getAttribute('aria-invalid'), 'true');
    assert.equal(await offline.page.locator('main table, main .empty').count(), 0);
    await offline.context.close();

    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Skip to content');
    await page.keyboard.press('Enter');
    assert.equal(await page.evaluate(() => document.activeElement.id), 'main');

    await visit(`/admin/jobs/${world.queued}`);
    const cancel = page.getByRole('button', { name: 'Cancel job' });
    await cancel.focus();
    await page.keyboard.press('Enter');
    const question = page.getByRole('dialog', { name: /Cancel this job\?/ });
    await question.waitFor();
    assert.match(await question.innerText(), /QVEV-ED01/);
    assert.ok(await question.getByRole('button', { name: 'Confirm cancellation' }).isVisible());
    assert.ok(await question.getByLabel('Reason or ticket number (optional)').evaluate(e => e === document.activeElement), 'Enter in this field changes nothing.');
    await page.keyboard.press('Enter');
    await page.keyboard.press('Escape');
    await question.waitFor({ state: 'hidden' });
    assert.ok(await cancel.evaluate(e => e === document.activeElement), 'The focus is back on the button.');
    await cancel.press('Enter');
    await question.getByRole('button', { name: 'Go back' }).press('Enter');
    await question.waitFor({ state: 'hidden' });
    assert.deepEqual(changes, []);

    const does = async (button, message, confirm = true) => {
      await page.getByRole('button', { name: button, exact: true }).press('Enter');
      if (confirm) await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).press('Enter');
      await page.getByRole('status').filter({ hasText: message }).waitFor();
    };
    // "Go back" and the same button again in one moment: the second question has its own answer.
    await cancel.press('Enter');
    await question.getByRole('button', { name: 'Go back' }).evaluate((back, again) => { back.click(); again.click(); }, await cancel.elementHandle());
    await question.getByRole('button', { name: 'Confirm' }).press('Enter');
    await page.getByRole('status').filter({ hasText: 'The job is cancelled.' }).waitFor();
    assert.equal(await cancel.count(), 0);
    await visit(`/admin/jobs/${world.failed}`);
    await does('Retry failed job', 'The job is queued again');
    assert.match(await page.getByRole('main').innerText(), /Queued/);
    assert.equal(await page.getByRole('button', { name: 'Retry failed job' }).count(), 0);
    assert.match(await rows(page, 'What happened, the newest first').nth(1).innerText(), /Retried/);
    assert.match(await rows(page, /Finished steps/).nth(1).innerText(), /load/);
    await page.getByRole('link', { name: 'Job audit' }).click();
    assert.equal(await page.getByLabel('Job ID').inputValue(), world.failed);
    assert.match(await rows(page, 'Audit entries').nth(1).innerText(), /staff job.retry/);
    assert.equal(await rows(page, 'Audit entries').count(), 3);
    await visit(`/admin/jobs/${world.succeeded}`);
    const fresh = page.getByRole('button', { name: 'Resubmit as new job' });
    assert.equal(await page.getByRole('button', { name: 'Retry failed job' }).count(), 0);
    await fresh.press('Enter');
    await page.getByRole('dialog', { name: /duplicate changes/ }).getByRole('button', { name: 'Go back' }).press('Enter');
    assert.equal(changes.length, 2);
    await does('Resubmit as new job', 'A new job was queued from the beginning.');
    const child = new URL(page.url()).pathname;
    assert.match(child, /^\/admin\/jobs\/[0-9a-f-]{36}$/);
    assert.notEqual(child, `/admin/jobs/${world.succeeded}`);
    assert.match(await page.getByRole('main').innerText(), /Queued/);
    assert.ok(!(await page.content()).includes(world.payload));
    await page.getByRole('link', { name: world.succeeded }).click();
    assert.equal(await fresh.count(), 0);
    await page.getByRole('link', { name: child.split('/').at(-1) }).click();
    await page.getByRole('link', { name: 'Job audit' }).click();
    const resubmission = await rows(page, 'Audit entries').nth(1).innerText();
    assert.match(resubmission, /staff job.resubmit/);
    assert.ok(resubmission.includes(world.succeeded));
    await visit('/admin/schedules');
    await does('Run now: nightly', 'An extra run of nightly is queued.');
    assert.match(page.url(), /\/admin\/jobs\/[0-9a-f-]{36}$/);
    await visit('/admin/webhooks');
    await page.setViewportSize({ width: 360, height: 640 });
    await does('Resume erp for customers in main', 'Deliveries to erp have resumed. Queued messages can now be sent.');
    await does(/^Send again: order\.changed to erp for main\/customers, reference WEBH-0001, message ID 0190/, 'The message is queued for another delivery with its original ID.');

    assert.ok(await page.getByRole('status').evaluate(e => {
      const bounds = e.getBoundingClientRect();
      return bounds.top >= 0 && bounds.bottom <= innerHeight;
    }), 'A result stays visible after reloading a scrolled page.');
    await page.setViewportSize({ width: 1280, height: 900 });

    await visit('/admin/logging');
    await does('Switch off detailed logging for operation case.update', 'This logging session has stopped.');
    assert.ok(await page.getByText('Detailed logging is off.').isVisible());
    const scope = page.getByLabel('Log activity for');
    await page.getByLabel('Contact ID').fill(world.contact);
    await scope.selectOption('job');
    assert.equal(await page.getByLabel('Job ID or job type').inputValue(), '');
    assert.equal(await page.getByLabel('Job ID or job type').getAttribute('list'), 'l-job');
    await scope.selectOption('operation');
    const operation = page.getByLabel('Operation name');
    assert.equal(await operation.getAttribute('list'), 'l-operation');
    await operation.fill('case.delete');
    await does('Switch on', 'There is no operation with this name.', false);
    assert.ok(await operation.evaluate(e => e === document.activeElement));
    assert.equal(await operation.getAttribute('aria-invalid'), 'true');
    assert.equal(await page.locator('#field-error').innerText(), 'There is no operation with this name.');
    await operation.fill('case.update');
    assert.equal(await operation.getAttribute('aria-invalid'), null);
    await does('Switch on', 'Detailed logging is on for 1 hour.', false);

    // Two people look at the same job, and the other one was faster.
    await visit(`/admin/jobs/${world.running}`);
    const second = await page.context().newPage();
    await second.goto(page.url());
    await does('Cancel job', 'Cancellation requested.');
    assert.match(await page.getByRole('main').innerText(), /Cancellation requested by/);
    assert.equal(await cancel.count(), 0);
    await second.getByRole('button', { name: 'Cancel job' }).click();
    await second.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
    await second.getByRole('status').filter({ hasText: 'Nothing was changed.' }).waitFor();
    await second.getByRole('link', { name: 'Refresh' }).click();
    assert.equal(await second.getByRole('button', { name: 'Cancel job' }).count(), 0);
    assert.equal(changes.length, 10);
    const stale = await page.context().newPage();
    await stale.goto(`${world.staff}/admin/logging`);

    // Storage may be blocked independently of the session cookie. Staff must still be able to sign out.
    await page.addInitScript(() => Object.defineProperty(window, 'sessionStorage', {
      get() { throw new DOMException('Storage disabled', 'SecurityError'); },
    }));
    await page.reload();

    await page.getByRole('button', { name: 'Sign out' }).press('Enter');
    await page.getByRole('heading', { name: 'Signed out' }).waitFor();
    // Sign out in the stale tab too. Starting sign-in here could silently open a fresh session.
    const next = second.waitForRequest(request => request.isNavigationRequest());
    await second.getByRole('button', { name: 'Sign out' }).press('Enter');
    assert.equal((await next).url(), `${world.staff}/admin/signed-out`);
    await second.getByRole('heading', { name: 'Signed out' }).waitFor();
    await second.close();
    // A change from a stale tab still goes through sign-in, returning to the same page without replaying the action.
    const stop = stale.getByRole('button', { name: 'Switch off detailed logging for operation case.update' });
    await stop.press('Enter');
    const signIn = stale.waitForRequest(request => request.isNavigationRequest());
    const returned = stale.waitForEvent('framenavigated', frame => frame.url() === `${world.staff}/admin/logging`);
    await stale.getByRole('dialog').getByRole('button', { name: 'Confirm' }).press('Enter');
    assert.equal((await signIn).url(), `${world.staff}/admin/sign-in?return=%2Fadmin%2Flogging`);
    await returned;
    await stop.waitFor();
    await stale.getByRole('button', { name: 'Sign out' }).press('Enter');
    await stale.getByRole('heading', { name: 'Signed out' }).waitFor();
    await stale.close();
    // The server refuses the unknown operation, and the browser reports every refusal.
    assert.deepEqual(problems.filter(text => !text.includes('status of 400')), []);
  },

  /** A person is signed in and opens a page of somebody else, once from a foreign site and once from a sister domain that gets the cookie sent. */
  async export() {
    const { page, problems, visit } = await open();
    await visit('/admin/problems?code=denied');
    const address = page.url();
    for (const [format, holds] of [['CSV', /^\uFEFFid,at,[^]*DEN1-ED01/], ['JSON', /"reference": "DEN1-ED01"/]]) {
      await page.getByRole('button', { name: `Export ${format}` }).click();
      const question = page.getByRole('dialog');
      assert.match(await question.innerText(), /can hold personal data/);
      await question.getByLabel(/^Reason/).fill('INC-7');
      const waiting = page.waitForEvent('download');
      await question.getByRole('button', { name: `Export ${format}` }).click();
      const file = await waiting;
      assert.match(file.suggestedFilename(), new RegExp(`^portaqor-problems-.*\\.${format.toLowerCase()}$`));
      assert.match(await readFile(await file.path(), 'utf8'), holds);
      await page.getByRole('status').filter({ hasText: 'Exported 1 row.' }).waitFor();
      assert.equal(page.url(), address, 'The filters stay.');
      assert.ok(await page.getByRole('button', { name: `Export ${format}` }).isEnabled());
    }
    assert.deepEqual(problems, []);
  },

  async forged() {
    const { context, page, visit } = await open();
    await visit('/admin');
    const target = `${world.staff}/admin/api/jobs/${world.queued}/cancel`;
    const result = {};
    for (const origin of [world.foreign, world.sister]) {
      const statuses = [];
      const other = await context.newPage();
      other.on('response', response => { if (response.url().startsWith(world.staff)) statuses.push(`${response.request().method()} ${response.status()}`); });

      for (const type of ['text/plain', 'application/x-www-form-urlencoded', 'multipart/form-data']) {
        await other.goto(origin);
        await other.evaluate(([action, enctype]) => {
          const form = Object.assign(document.createElement('form'), { action, method: 'post', enctype });
          form.append(Object.assign(document.createElement('input'), { name: '{"a":"', value: '"}' }));
          document.body.append(form);
          form.submit();
        }, [target, type]);
        await other.waitForURL(target);
        assert.match(await other.innerText('body'), /did not come from the staff page/);
      }

      await other.goto(origin);
      const read = await other.evaluate(async ([target, page]) => {
        const answers = [];
        const attempt = async (address, options) => answers.push(await fetch(address, { credentials: 'include', ...options }).then(async r => `${r.type} ${await r.text()}`, () => 'blocked'));
        await attempt(target, { method: 'POST', body: '{}', mode: 'no-cors' });
        await attempt(target, { method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json', 'X-Portaqor-Staff': '1' } });
        await attempt(page, {});
        await attempt(page, { mode: 'no-cors' });
        const frame = Object.assign(document.createElement('iframe'), { src: page });
        document.body.append(frame);
        await new Promise(done => { frame.onload = done; setTimeout(done, 2000); });
        return answers;
      }, [target, `${world.staff}/admin/jobs`]);
      // Even a request that asks for no answer is refused, and then the browser hides the refusal too.
      assert.deepEqual(read, ['blocked', 'blocked', 'blocked', 'blocked']);
      assert.ok(!(await Promise.all(other.frames().slice(1).map(frame => frame.content().catch(() => '')))).join('').includes('FA1K-ED01'), 'The page is not shown in a frame.');
      assert.equal(statuses.filter(status => status === 'POST 403').length, 3, statuses.join());
      assert.ok(!statuses.includes('POST 200'), statuses.join());
      result[origin] = statuses;
      await other.close();
    }
    // The person is still signed in and works on.
    await visit(`/admin/jobs/${world.queued}`);
    assert.match(await page.getByRole('main').innerText(), /Queued/);
    console.log(JSON.stringify(result));
  },

  /** Text that others wrote stays text, content stays hidden, and the policy would stop a script that came in all the same. */
  async markup() {
    const { page, problems, bodies, visit } = await open();
    let shown = 0;
    for (const address of Object.values(world.pages)) {
      await visit(address);
      const found = await page.evaluate(markup => ({
        text: document.body.innerText.split(markup).length - 1,
        made: document.querySelectorAll('img, [onerror]').length,
        hidden: document.documentElement.outerHTML,
      }), world.markup);
      shown += found.text;
      assert.equal(found.made, 0, address);
      assert.ok(!found.hidden.includes(world.payload), address);
    }
    assert.ok(shown >= 8, `Shown ${shown} times.`);
    assert.deepEqual(problems, []);
    assert.ok(!(await Promise.all(bodies)).some(body => body.includes(world.payload)), 'No answer contains hidden content.');

    const stopped = await page.evaluate(async () => {
      const violations = [];
      document.addEventListener('securitypolicyviolation', event => violations.push(event.effectiveDirective));
      const script = document.createElement('script');
      try { script.text = 'window.broken = 1'; } catch { violations.push('text'); }
      try { document.body.innerHTML += '<img src=x onerror="window.broken = 1">'; } catch { violations.push('markup'); }
      document.body.append(Object.assign(document.createElement('img'), { src: 'https://elsewhere.example.test/x.png' }));
      await fetch('https://elsewhere.example.test/').catch(() => {});
      await new Promise(done => setTimeout(done, 200));
      return { violations, broken: window.broken };
    });
    assert.equal(stopped.broken, undefined);
    for (const name of ['text', 'markup', 'img-src', 'connect-src']) assert.ok(stopped.violations.includes(name), `${name}: ${stopped.violations}`);
  },
};

try {
  await checks[check]();
} finally {
  await browser.close();
}
