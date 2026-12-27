// The public page: a question without sign-in, its limits, and a report that only this visitor can open.
import { unique } from './data.mjs';
import { askStatus, backend, calls, compose, expect, proxyLog, test } from './pw.mjs';

/**
 * The limit for one case number counts over all visitors, so each browser of a run asks about cases of its own: one of each
 * list, and never C-1004, which the journey asks about.
 */
const caseOf = (project, cases) => {
  const n = cases[['chromium', 'firefox', 'webkit', 'chrome', 'msedge'].indexOf(project)];
  return [`C-${1000 + n}`, `90${100 + n}`];
};

test('a visitor reads a status without a token, and a report that no address or log names @every-browser', async ({ open }, testInfo) => {
  test.setTimeout(240_000);
  const [number, postcode] = caseOf(testInfo.project.name, [5, 6, 7, 8, 9]);
  const page = await open(null, '/status');
  const seen = calls(page);
  const tokens = [];
  page.on('request', (request) => { if (request.url().includes('/_services/auth/token')) tokens.push(request.url()); });

  await askStatus(page, number, 'wrong');
  await expect(page.locator('#message')).toHaveText('No matching case. Check the case number and postcode on your letter.');
  await askStatus(page, number, postcode);
  await expect(page.locator('#message')).toHaveText(/^.+: .+$/);
  const status = await page.locator('#message').textContent();

  const started = await askStatus(page, number, postcode, { button: 'Create a report', path: '/jobs/case.report' });
  // A visitor's job is opened with the key of the request that started it.
  const key = started.request().headers()['idempotency-key'];
  await expect(page.locator('#message')).toHaveText(status, { timeout: 60_000 });
  expect(tokens).toEqual([]);
  expect(seen.filter((call) => call.headers.authorization || call.headers.cookie)).toEqual([]);
  // The key travels in a header, never in an address.
  expect(key.length).toBeGreaterThan(20);
  expect(seen.some((call) => call.headers['portaqor-job-key'] === key)).toBe(true);
  for (const [place, text] of [['an address', seen.map((call) => call.url).join('\n')], ['the log of the proxy', proxyLog()],
    ['the address of the page', page.url()]])
    expect(text.includes(key), `the key of the job is in ${place}`).toBe(false);
});

test('after five wrong guesses for one case, even the right postcode is refused @every-browser', async ({ open }, testInfo) => {
  test.setTimeout(240_000);
  const [caseNumber, postcode] = caseOf(testInfo.project.name, [1, 2, 3, 10, 11]);
  // All browsers of a run share one address, so this one would first wait out the calls of the one before. None are counted now.
  compose('exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-d', 'portaqor', '-v', 'ON_ERROR_STOP=1', '-c', 'DELETE FROM portaqor.counter');
  const page = await open(null, '/status');
  for (let attempt = 0; attempt < 5; attempt++)
    expect((await askStatus(page, caseNumber, `wrong-${unique()}`)).status()).toBe(403);
  const sixth = async () => {
    await page.getByLabel('Postcode').fill(postcode);
    await page.getByRole('button', { name: 'Show the status' }).click();
    await expect(page.locator('#message')).toHaveText(/^Too many attempts\. Try again in \d+ seconds\.$/);
  };
  await page.getByLabel('Case number').fill(caseNumber);
  await sixth();
  // Another case is still answered from this address, so the refusal above belongs to the case that was guessed.
  expect((await askStatus(page, `C-9${unique().slice(0, 4)}`, 'wrong')).status()).toBe(403);
  await page.getByLabel('Case number').fill(caseNumber);
  await sixth();
});

test('an answer that comes late does not replace the answer to a newer question', async ({ open }) => {
  compose('exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-d', 'portaqor', '-v', 'ON_ERROR_STOP=1', '-c', 'DELETE FROM portaqor.counter');
  const page = await open(null, '/status');
  let release;
  const gate = new Promise((resolve) => (release = resolve));
  let held = 0;
  await page.route('**/operations/case.status', async (route) => {
    if (route.request().postData()?.includes('late')) { held++; await gate; }
    await route.fulfill({ response: await route.fetch() });
  });
  await page.getByLabel('Case number').fill('C-1006');
  await page.getByLabel('Postcode').fill('late');
  await page.getByLabel('Type the word "person"').fill('person');
  await page.getByRole('button', { name: 'Show the status' }).click();
  await expect.poll(() => held).toBe(1);
  await page.getByLabel('Postcode').fill('90106');
  await page.getByRole('button', { name: 'Show the status' }).click();
  await expect(page.locator('#message')).toHaveText(/^.+: .+$/);
  const status = await page.locator('#message').textContent();
  const answered = page.waitForResponse((response) => response.request().postData()?.includes('late') === true);
  release();
  await (await answered).finished();
  await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 500)));
  await expect(page.locator('#message')).toHaveText(status);
});

test('a visitor without tab storage can still see the report on a phone', async ({ open }) => {
  const page = await open(null, '/status', { viewport: { width: 320, height: 568 } });
  await page.addInitScript(() => Object.defineProperty(window, 'sessionStorage', {
    get() { throw new DOMException('Storage disabled', 'SecurityError'); },
  }));
  await page.reload();
  await askStatus(page, 'C-1007', '90107', { button: 'Create a report', path: '/jobs/case.report' });
  await expect(page.locator('#report-help')).toContainText('Keep this tab open');
  await expect(page.locator('#message .badge')).toBeVisible({ timeout: 60_000 });
  await expect(page.locator('#message')).toBeInViewport({ ratio: 1 });
  await expect(page.locator('#report')).toBeFocused();
  await page.screenshot({ path: test.info().outputPath('report-without-storage-320.png') });
});

test('an unreadable report key leaves a visitor able to check the status again', async ({ open }) => {
  const page = await open(null, '/status', { viewport: { width: 320, height: 568 } });
  const slot = await page.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const job = await portaqor.startJob('case.report', { caseNumber: 'C-1006', postcode: '90106', captcha: 'person' }, { remember: 'report' });
    const name = Object.keys(sessionStorage).find(key => sessionStorage.getItem(key).includes(job.id));
    if (!name) throw new Error('The report was not saved.');
    sessionStorage.setItem(name, '{');
    return name;
  });
  await page.reload();
  await expect(page.locator('#message')).toContainText('could not be reopened');
  expect(await page.evaluate(name => sessionStorage.getItem(name), slot)).toBeNull();
  await askStatus(page, `C-9${unique().slice(0, 4)}`, 'wrong');
  await expect(page.locator('#message')).toContainText('No matching case.');
  await expect(page.locator('#message')).toBeInViewport({ ratio: 1 });
  await expect(page.getByRole('button', { name: 'Show the status' })).toBeFocused();
  await page.screenshot({ path: test.info().outputPath('no-match-320.png') });
});

test('a report still starting on reload can be checked again without a second start @every-browser', async ({ open }) => {
  const page = await open(null, '/status');
  // Lose the first response after dispatch. The tab stores the start key before invoking fetch.
  await page.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const sent = Promise.withResolvers();
    window.fetch = () => { sent.resolve(); return new Promise(() => {}); };
    void portaqor.startJob('case.report', { caseNumber: 'C-1006', postcode: '90106', captcha: 'person' }, { remember: 'report' });
    await sent.promise;
  });
  await page.addInitScript(() => {
    const send = window.fetch;
    window.starts = window.lookups = 0;
    window.fetch = (url, options) => {
      if (String(url).endsWith('/job-starts/case.report')) {
        if (++window.lookups === 2) return Response.json({ code: 'unavailable' }, { status: 503, headers: { 'Retry-After': '60' } });
        return new Response(null, { status: 204 });
      }
      if (String(url).endsWith('/jobs/case.report')) {
        window.starts++;
        return Response.json({ code: 'denied' }, { status: 403 });
      }
      return send(url, options);
    };
  });
  await page.reload();
  const report = page.locator('#report');
  await expect(report).toHaveText('Check previous report');
  await report.click();
  await expect(page.locator('#message')).toContainText('Could not check the previous report');
  await report.click();
  await expect(page.locator('#message')).toContainText('Waiting for the previous report');
  expect(await page.evaluate(() => [window.starts, window.lookups])).toEqual([0, 3]);
  await page.getByRole('button', { name: 'Forget pending report' }).click();
  await expect(report).toHaveText('Create a report');
  await page.reload();
  await expect(report).toBeEnabled();
  expect(await page.evaluate(() => window.lookups)).toBe(0);
});

test('a report that ends late leaves the key of one that was started meanwhile', async ({ open }, testInfo) => {
  const [number, postcode] = caseOf(testInfo.project.name, [5, 6, 7, 8, 9]);
  const page = await open(null, '/status');
  let release;
  const held = new Promise((resolve) => { release = resolve; });
  await page.route(`${backend}/**/events`, async (route) => { await held; await route.continue(); });
  await askStatus(page, number, postcode, { button: 'Create a report', path: '/jobs/case.report' });
  const kept = () => page.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    return (await portaqor.resumeJob('report'))?.id;
  });
  await expect.poll(kept).toBeTruthy();
  const first = await kept();
  const second = await page.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const job = await portaqor.startJob('case.report', { caseNumber: 'C-1007', postcode: '90107', captcha: 'person' }, { remember: 'report' });
    return job.id;
  });
  expect(second).not.toBe(first);
  release();
  await expect(page.locator('#message')).toHaveText(/^.+: .+$/, { timeout: 60_000 });
  // A read proves the new job kept the right visitor key without sending that key to the test runner.
  expect(await page.evaluate(async () => {
    const { portaqor } = await import('/sample.js');
    const job = await portaqor.resumeJob('report');
    return (await job.state()).id;
  })).toBe(second);
});
