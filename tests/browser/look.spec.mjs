// Every page of the sample in light and dark and on a narrow screen. The screenshots in artifacts/browser/shots are for people.
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { backend, choose, expect, openCase, orderNumberFile, portals, scan, startImport, test } from './pw.mjs';
import { highContrast, reflow, scanWidths, skipNavigation, tab, widths } from './reflow.mjs';

const shots = path.join(import.meta.dirname, '../../artifacts/browser/shots');

async function checkMark(page) {
  await expect(page.locator('link[rel="icon"]')).toHaveAttribute('href', '/mark.svg');
  const logo = page.locator('header .site img');
  await expect(logo).toHaveAttribute('src', '/mark.svg');
  await expect(logo).toBeVisible();
  await logo.evaluate(image => image.decode());
}

test('each portal serves the same mark as the public site', async ({ open }) => {
  const original = readFileSync(new URL('../../docs/images/mark.svg', import.meta.url));
  for (const portal of Object.keys(portals)) {
    const page = await open(null, '/', { portal });
    await checkMark(page);
    const response = await page.request.get(new URL('/mark.svg', page.url()).href);
    expect(response.status()).toBe(200);
    expect(response.headers()['content-type']).toMatch(/^image\/svg\+xml\b/);
    expect(await response.body()).toEqual(original);
  }
});

/** No page scrolls sideways, and the accessibility scan finds nothing, whatever the colours and the width. */
async function look(page, name) {
  await checkMark(page);
  const route = new URL(page.url()).pathname.replace(/\/$/, '');
  if (['/cases', '/orders', '/status', '/case-notes'].includes(route)) {
    const active = page.locator('nav [aria-current]');
    await expect(active).toHaveAttribute('href', route === '/case-notes' ? '/cases' : route);
    await expect(active).toHaveAttribute('aria-current', route === '/case-notes' ? 'location' : 'page');
  }
  const wrong = [];
  for (const colorScheme of ['light', 'dark'])
    for (const width of widths) {
      await page.emulateMedia({ colorScheme });
      await page.setViewportSize({ width, height: 800 });
      const problem = await page.evaluate(reflow);
      if (problem) wrong.push(`${name} ${colorScheme} ${width}: ${problem}`);
      // The page follows the colours that the reader has chosen: dark is dark.
      // A page without a background of its own reports a transparent one, which tells nothing about what the reader sees.
      const background = await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor);
      const [red, green, blue, alpha = 1] = background.match(/[\d.]+/g).map(Number);
      if (alpha !== 1 || [red, green, blue].every((part) => part < 80) !== (colorScheme === 'dark'))
        wrong.push(`${name} in ${colorScheme} has the background ${background}`);
      await page.screenshot({ path: path.join(shots, `${name}-${colorScheme}-${width}.png`), fullPage: true });
      if (!scanWidths.has(width)) continue;
      wrong.push(...(await scan(page)).map((violation) => `${name} ${colorScheme} ${width}: ${violation}`));
    }
  expect.soft(wrong).toEqual([]);
}

test('the pages of a signed-out visitor', async ({ open }) => {
  for (const address of ['/cases', '/orders', '/status', `/case-notes?id=${caseId(1)}`]) {
    const page = await open(null, address);
    const signIn = page.getByRole('link', { name: 'Sign in', exact: true });
    await expect(signIn).toBeVisible();
    const current = new URL(page.url());
    const login = new URL(await signIn.getAttribute('href'), current);
    expect(login.pathname).toBe('/SignIn');
    expect(login.searchParams.get('returnUrl')).toBe(current.pathname + current.search);
    await look(page, `signed-out-${address.split('?')[0].slice(1)}`);
  }
});

test('the pages of a signed-in visitor, with a case, an import and the notes', async ({ open }) => {
  const page = await open('ada');
  await expect(page.locator('#cases tr').first()).toBeVisible();
  await look(page, 'cases');
  const dialog = await openCase(page, 'C-1001');
  await expect(dialog.locator('#files li').first()).toBeVisible();
  await expect(dialog.locator('#comments li').first()).toBeVisible();
  await look(page, 'case');
  await page.setViewportSize({ width: 768, height: 800 });
  await expect(dialog.locator('#comments-heading')).toBeInViewport({ ratio: 1 });
  await dialog.getByLabel('Comment', { exact: true }).focus();
  await tab(page, dialog.getByRole('button', { name: 'Send' }));
  await page.screenshot({ path: path.join(shots, 'comments-768.png') });
  await dialog.getByRole('link', { name: 'View case notes' }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Notes of case C-1001');
  await look(page, 'case-notes');

  await page.goto(`${portals.customers}/orders`);
  const waiting = await startImport(page, 'orders.csv', orderNumberFile().buffer);
  await expect(waiting.locator('.state')).toHaveText('Waiting for approval');
  await look(page, 'orders');
  await page.setViewportSize({ width: 768, height: 800 });
  const stop = await waiting.getByRole('button', { name: 'Stop' }).boundingBox();
  const copy = await waiting.getByRole('button', { name: 'Copy link' }).boundingBox();
  expect(stop.x - copy.x - copy.width).toBeGreaterThan(32);
  const approver = await open('bram', await waiting.getByRole('link', { name: 'Approval link' }).getAttribute('href'));
  await expect(approver.locator('#jobs li').getByRole('button', { name: 'Approve' })).toBeVisible();
  await look(approver, 'approval');
  await waiting.getByRole('button', { name: 'Stop' }).click();

  await page.goto(`${portals.customers}/status`);
  await look(page, 'status');
});

test('new case and keyboard access to a long conversation', async ({ open }) => {
  const page = await open('ada');
  const dialog = page.getByRole('dialog');
  await page.getByRole('button', { name: 'New case' }).click();
  await expect(dialog.getByLabel('Share with account')).toBeVisible();
  await expect(dialog.getByLabel('Title', { exact: true })).toBeFocused();
  await look(page, 'new-case');
  await page.keyboard.press('Escape');

  // Add older updates for this reader only. Keep the actual recent messages at the end.
  await page.route(`${backend}/**/operations/case.comments`, async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    const response = await route.fetch();
    const json = await response.json();
    const older = Array.from({ length: 6 }, (_, index) => ({ smp_text: `Earlier update ${index + 1}` }));
    await route.fulfill({ response, json: { ...json, items: [...older, ...json.items] } });
  });
  for (const width of [1280, 768, 320]) {
    await page.setViewportSize({ width, height: 800 });
    await openCase(page, 'C-1001');
    const list = dialog.locator('#comments');
    await expect(list).toContainText('Earlier update 1');
    expect(await list.evaluate(node => node.scrollHeight > node.clientHeight)).toBe(true);
    expect(await dialog.evaluate(node => node.scrollHeight > node.clientHeight)).toBe(true);
    await dialog.getByLabel('Comment', { exact: true }).focus();
    const send = dialog.getByRole('button', { name: 'Send' });
    await tab(page, send);
    await page.screenshot({ path: path.join(shots, `conversation-${width}.png`) });
    const clearance = await send.evaluate(button => {
      const modal = button.closest('dialog');
      const frame = modal.getBoundingClientRect(), box = button.getBoundingClientRect();
      const style = getComputedStyle(button);
      const ring = parseFloat(style.outlineWidth) + parseFloat(style.outlineOffset);
      const left = frame.left + modal.clientLeft, top = frame.top + modal.clientTop;
      return Math.min(box.left - left, box.top - top, top + modal.clientHeight - box.bottom,
        left + modal.clientWidth - box.right) - ring;
    });
    expect(clearance, `Send focus ring at ${width}px`).toBeGreaterThanOrEqual(0);
    await expect(dialog.locator('#case-heading')).toBeInViewport({ ratio: 1 });
    await expect(dialog.getByRole('button', { name: 'Close' })).toBeInViewport({ ratio: 1 });
    await page.keyboard.press('Escape');
  }
});

test('the service desk links to each service and sign-in returns to the workspace', async ({ open }) => {
  const page = await open(null, '/');
  const directory = page.getByRole('main').getByRole('link');
  const signIn = page.getByRole('link', { name: 'Sign in', exact: true });
  for (const address of ['/', '/workspace']) {
    if (address !== '/') await page.goto(portals.customers + address);
    await expect(signIn).toBeVisible();
    expect(await directory.evaluateAll(links => links.map(link => link.pathname))).toEqual(['/cases', '/orders', '/status']);
    await look(page, address === '/' ? 'home' : 'workspace');
  }
  await signIn.click();
  await choose(page, 'ada');
  await page.waitForURL(url => url.pathname.replace(/\/$/, '') === '/workspace');
  await expect(page.getByRole('link', { name: 'Sign out' })).toBeVisible();
  await highContrast(page);
  await skipNavigation(page);
  await tab(page, directory.first());
  await page.screenshot({ path: path.join(shots, 'workspace-forced-320.png') });
  await page.emulateMedia({ forcedColors: 'none' });
  await page.keyboard.press('Enter');
  await expect(page.locator('#cases tr').first()).toBeVisible();
  await highContrast(page);
  await skipNavigation(page);
  await tab(page, page.getByRole('button', { name: 'New case' }));
  await tab(page, page.locator('#search input[name=search]'));
  const query = 'Something that cannot match any seeded case';
  await page.keyboard.type(query);
  await page.keyboard.press('Enter');
  await expect(page.locator('#cases tr')).toHaveCount(0);
  await expect(page.locator('#list-message')).toHaveText('No matching cases. Try a different title or clear the search.');
  expect(await page.evaluate(reflow)).toBeUndefined();
  const filter = page.locator('#filter-query');
  await expect(filter).toBeVisible();
  await expect(filter).toHaveText(query);
  expect(await filter.evaluate(node => [...node.getClientRects()].every(box => box.left >= 0 && box.right <= innerWidth))).toBe(true);
  // Chromium loses the emulated system palette when it stitches a full-page screenshot.
  await page.setViewportSize({ width: 320, height: 800 });
  await page.screenshot({ path: path.join(shots, 'empty-forced-320.png') });
  await page.emulateMedia({ forcedColors: 'none', colorScheme: 'light' });
  await expect(filter).toBeInViewport({ ratio: 1 });
  expect(await scan(page)).toEqual([]);
  await page.screenshot({ path: path.join(shots, 'filter-320.png') });
  await page.getByRole('button', { name: 'Clear filter' }).press('Enter');
  await expect(page.getByLabel('Title contains')).toHaveValue('');
  await expect(page.getByLabel('Title contains')).toBeFocused();
  await expect(filter).toBeHidden();
  await expect(page.locator('#cases tr').first()).toBeVisible();
  await page.screenshot({ path: path.join(shots, 'cleared-320.png') });
});

test('the applied title is separate from a draft and a failed search never labels earlier rows', async ({ open }) => {
  const page = await open('ada');
  const input = page.getByLabel('Title contains');
  const results = page.locator('#cases tr');
  await expect(results.first()).toBeVisible();
  await input.fill('Pump');
  await input.press('Enter');
  await expect(results).toHaveCount(1);
  const query = 'M'.repeat(50);
  await input.fill(query);
  await expect(page.locator('#filter-query')).toHaveText('Pump');
  await page.route(`${backend}/**/operations/case.list`, async route => {
    if (!route.request().postData()?.includes(query)) return route.fallback();
    await route.fulfill({ response: await route.fetch(), status: 403, json: { code: 'denied' } });
  });
  await page.setViewportSize({ width: 320, height: 800 });
  await input.press('Enter');
  await expect(page.locator('#list-message')).toHaveText('This item is unavailable or you do not have permission to continue.');
  await expect(results).toHaveCount(0);
  await expect(page.locator('#filter-query')).toHaveText(query);
  expect(await page.evaluate(reflow)).toBeUndefined();
  await page.getByRole('button', { name: 'Clear filter' }).click();
  await expect(results.first()).toBeVisible();
});

test('a long case title and filename wrap inside the list and dialog', async ({ open }) => {
  const page = await open('ada', '/orders');
  const title = 'S'.repeat(100), file = 'M'.repeat(120) + '.txt';
  // Give just this reader long values. Leave the shared cases and files untouched.
  for (const [operation, field, value] of [['case.list', 'smp_title', title], ['case.files.list', 'name', file]]) {
    await page.route(`${backend}/**/operations/${operation}`, async route => {
      if (route.request().method() !== 'POST') return route.fallback();
      const response = await route.fetch();
      const json = await response.json();
      for (const row of json.items) row[field] = value;
      await route.fulfill({ response, json });
    });
  }
  await page.setViewportSize({ width: 320, height: 640 });
  await page.goto(portals.customers + '/cases');
  const opener = page.locator('#cases tr').filter({ hasText: 'C-1001' }).getByRole('button');
  await expect(opener).toContainText(title);
  expect(await page.evaluate(reflow)).toBeUndefined();
  await page.screenshot({ path: path.join(shots, 'long-title-320.png') });
  await opener.press('Enter');
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('#files')).toContainText(file);
  expect(await page.evaluate(reflow)).toBeUndefined();
  await dialog.getByRole('button', { name: file, exact: true }).first().scrollIntoViewIfNeeded();
  await page.screenshot({ path: path.join(shots, 'long-file-320.png') });
  // The last action and Close must both stay within reach on a tall phone.
  await dialog.getByLabel('Comment', { exact: true }).focus();
  await tab(page, dialog.getByRole('button', { name: 'Send' }));
  await expect(dialog.getByRole('button', { name: 'Close' })).toBeInViewport({ ratio: 1 });
  await page.screenshot({ path: path.join(shots, 'comments-320.png') });
  await highContrast(page);
  await page.keyboard.press('Escape');
  await expect(opener).toBeFocused();
});
