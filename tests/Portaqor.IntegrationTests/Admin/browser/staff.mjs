// Runs one check of StaffBrowserTests in Chromium or WebKit: node staff.mjs <check> <world as JSON>. A failed assertion ends the process with an error.
import assert from 'node:assert/strict';
import { access } from 'node:fs/promises';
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

const checks = {
  /** Every page in both colours, wide and narrow. The screenshots are for people. */
  async look() {
    // Without motion: a colour that is still changing into the other theme would be measured for the scan.
    const { page, problems, visit } = await open({ reducedMotion: 'reduce' });
    const axe = await access('/axe/axe.min.js').then(() => true, () => false);
    const wrong = [];
    const pages = {
      ...world.pages,
      succeeded: `/admin/jobs/${world.succeeded}`, running: `/admin/jobs/${world.running}`, activity: `/admin/audit?job=${world.failed}`,
      question: `/admin/jobs/${world.queued}`, wrong: '/admin/jobs?contact=x', empty: '/admin/jobs?type=nothing', unknown: '/admin/nothing', 'signed-out': '/admin/signed-out',
    };
    // Only the scan needs a script that the policy of the page refuses.
    if (axe) await page.context().newCDPSession(page).then(session => session.send('Page.setBypassCSP', { enabled: true }));
    for (const [name, address] of Object.entries(pages)) {
      await visit(address, name === 'unknown' ? 404 : 200);
      if (name === 'question') await page.getByRole('button', { name: 'Cancel job' }).click();
      if (axe) await page.addScriptTag({ path: '/axe/axe.min.js' });
      for (const colorScheme of ['light', 'dark'])
        for (const width of [1280, 768, 360]) {
          await page.emulateMedia({ colorScheme });
          await page.setViewportSize({ width, height: 900 });
          const { overflow, cut } = await page.evaluate(() => ({
            overflow: Math.max(document.documentElement.scrollWidth - innerWidth, ...[...document.querySelectorAll('.scroll')].map(e => e.scrollWidth - e.clientWidth)),
            cut: [...document.querySelectorAll('main *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1 && !e.closest('pre')).map(e => e.outerHTML.slice(0, 90)).slice(0, 3),
          }));
          if (overflow > 0) wrong.push(`${name} at ${width} px is ${overflow} px too wide: ${cut.join(' ')}`);
          await page.screenshot({ path: `/shots/${name}-${colorScheme}-${width}.png`, fullPage: true });
          if (!axe) continue;
          const { violations } = await page.evaluate(() => globalThis.axe.run(document, { runOnly: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'] }));
          for (const { id, nodes } of violations) wrong.push(`axe ${name} ${colorScheme} ${width}: ${id} ${nodes.slice(0, 2).map(node => node.html.slice(0, 160) + ' ' + node.failureSummary.replaceAll('\n', ' ')).join(' / ')}`);
        }
    }
    // The browser reports the unknown address itself.
    assert.deepEqual([...wrong, ...new Set(problems.filter(text => !text.includes('status of 404')))], []);
  },

  /** From the number that a visitor reads out, and from a contact, to everything about it. */
  async find() {
    const { page, problems, visit } = await open();
    await visit('/admin/reference');
    await page.getByRole('textbox', { name: 'Reference number' }).fill(' den1ed01');
    await page.keyboard.press('Enter');
    await page.getByRole('heading', { level: 1, name: 'Reference DEN1-ED01' }).waitFor();
    assert.match(await rows(page, 'Denied and failed requests').nth(1).innerText(), /No permission reaches this record/);
    assert.match(await rows(page, 'Log entries').nth(1).innerText(), /Denied: the case belongs to another account/);
    assert.equal(await page.getByRole('link', { name: 'Open in the telemetry system' }).first().getAttribute('href'), `https://telemetry.example.test/trace/${world.trace}?ref=DEN1-ED01`);

    await visit('/admin/audit');
    const all = await rows(page, 'Audit entries').count();
    await page.getByLabel('Contact ID').fill(world.contact);
    await page.getByLabel('Operation').fill('operation case.update');
    await page.getByLabel('Reference').fill('AVD1-T001');
    await page.getByRole('button', { name: 'Show' }).click();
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
    assert.deepEqual(problems, []);
  },

  /** What runs, what waits and what does not answer. */
  async see() {
    const { page, problems, visit } = await open();
    await visit('/admin');
    const text = await page.getByRole('main').innerText();
    for (const part of ['PostgreSQL', 'Dataverse', 'worker-1', 'main, jobs: ', 'Remaining requests 5,312', 'Paused receivers']) assert.ok(text.includes(part), part);
    await page.getByRole('link', { name: 'Running jobs' }).click();
    assert.equal(await rows(page, 'Jobs').count(), 2);
    assert.match(await rows(page, 'Jobs').nth(1).innerText(), /First started/);
    await page.getByRole('link', { name: 'import' }).click();
    assert.match(await page.getByRole('main').innerText(), /worker-1/);
    assert.match(await page.getByRole('main').innerText(), /Worker lease until/);
    assert.equal(await page.getByRole('button', { name: 'Cancel job' }).count(), 0);
    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Jobs' }).click();
    await page.getByLabel('Job ID').fill(world.failed);
    await page.getByRole('button', { name: 'Show' }).click();
    assert.equal(await rows(page, 'Jobs').count(), 2);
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
    assert.match(await rows(page, 'Messages to other systems').nth(1).innerText(), /503/);
    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Incoming events' }).click();
    assert.match(await page.getByRole('main').innerText(), /evt-1/);
    assert.deepEqual(problems, []);
  },

  /** The HTTP loopback sample cannot carry secure staff cookies in WebKit. This host and identity provider use HTTPS. */
  async webkit() {
    const { page, problems, visit } = await open({ viewport: { width: 390, height: 844 } });
    await visit('/admin/jobs');
    await page.getByLabel('Job ID').fill(world.succeeded);
    await page.getByRole('button', { name: 'Show' }).click();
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

  /** Only with the keyboard: a question first, then the change, then a message, and nothing happens after "Go back". */
  async change() {
    const { page, problems, visit } = await open();
    const changes = [];
    page.on('request', request => { if (request.method() !== 'GET') changes.push(new URL(request.url()).pathname); });
    await visit('/admin');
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
    assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Go back');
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
    await does('Run now: nightly', 'The schedule nightly runs now.');
    assert.match(page.url(), /\/admin\/jobs\/[0-9a-f-]{36}$/);
    await visit('/admin/webhooks');
    await does('Resume erp of customers', 'Waiting messages to erp are sent now.');
    await does('Send again: order.changed to erp', 'The message is sent again.');

    await visit('/admin/logging');
    await page.getByLabel('For one').selectOption('operation');
    await page.getByLabel('Contact ID, operation, job ID or job type').fill('case.delete');
    await does('Switch on', 'There is no operation with this name.', false);
    await page.getByLabel('Contact ID, operation, job ID or job type').fill('case.update');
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
    await second.close();
    assert.equal(changes.length, 9);

    await page.getByRole('button', { name: 'Sign out' }).press('Enter');
    await page.getByRole('heading', { name: 'Signed out' }).waitFor();
    // The server refuses the unknown operation, and the browser reports every refusal.
    assert.deepEqual(problems.filter(text => !text.includes('status of 400')), []);
  },

  /** A person is signed in and opens a page of somebody else, once from a foreign site and once from a sister domain that gets the cookie sent. */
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
