// Run both samples as a customer would. Only the portal HTML and the files uploaded by its owner are fixtures.
// Authentication, permissions, streams, operation results and writes go through Mirage and the two real hosts.
import { execSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { accountId } from '../../samples/environment/mirage/model.mjs';
import { changeSet, loadRows } from '../../samples/environment/tools.mjs';
import { rows, unique } from './data.mjs';
import { backend, choose, expect, portals, test } from './pw.mjs';

const root = path.resolve(import.meta.dirname, '../..');
const sample = name => readFile(path.join(root, 'samples/browser', name), 'utf8');
const scripts = {};

test.beforeAll(async () => {
  const folder = await mkdtemp(path.join(tmpdir(), 'pq-consumers-'));
  try {
    const env = { ...process.env, PORTAQOR_BROWSER_EXAMPLES: folder, npm_config_offline: 'true' };
    delete env.FORCE_COLOR;
    const cwd = path.join(root, 'src/client');
    // run.mjs also supports a fresh checkout with just npm ci.
    if (!existsSync(path.join(cwd, 'dist/types/index.d.ts'))) execSync('npm run build', { cwd, stdio: 'inherit', env });
    execSync('npm run pack:check', { cwd, stdio: 'inherit', env });
    for (const file of ['app.js', 'portaqor-client.classic.js']) scripts[file] = await readFile(path.join(folder, file), 'utf8');
    scripts['case-form.js'] = await sample('case-form.js');
  } finally {
    await rm(folder, { recursive: true, force: true });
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
    const html = (await sample('case-form.html')).replace('https://api.example.com', backend).replaceAll('CASE_ID', caseId);
    const page = await visit(open, 'ada', html);
    const app = await visit(open, 'bram', '<!doctype html><title>Typed app</title>');
    const saves = [], streams = [];
    page.on('request', request => {
      if (request.method() === 'POST' && request.url().endsWith('/operations/case.form.save')) saves.push(request);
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
        panel.view = mountCase(client, caseId, {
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
    await page.close();
    await app.close();
  } finally {
    await changeSet('main', [{ method: 'DELETE', path: `smp_cases(${caseId})` }]);
  }
});
