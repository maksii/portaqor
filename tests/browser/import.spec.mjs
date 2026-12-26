// The import of orders: the file types of the sample, a dry run, a rejected approval and a stopped import.
import { readFile } from 'node:fs/promises';
import { orderNumber, ordersWith } from './data.mjs';
import { backend, calls, expect, portals, startImport as start, test } from './pw.mjs';
import { workbook } from './xlsx.mjs';

test('the page takes the file types that the sample names, and a workbook is imported', async ({ open }) => {
  const source = await readFile(new URL('../../samples/Sample.Host/Orders/OrderFile.cs', import.meta.url), 'utf8');
  const types = [...source.match(/Types = \[(.*?)\]/)[1].matchAll(/"(.+?)"/g)].map((match) => match[1]);
  const ada = await open('ada', '/orders');
  await expect(ada.getByLabel('File', { exact: true })).toHaveAttribute('accept', types.join(','));

  const [first, second] = [orderNumber(), orderNumber()];
  const file = workbook([['Number', 'Total'], [first, 5], [second, 6.25]]);
  const checked = await start(ada, 'orders.xlsx', file, { dryRun: true });
  await expect(checked.locator('.result')).toHaveText('3 rows checked. 1 invalid or duplicate row. No orders added.', { timeout: 60_000 });
  expect(await ordersWith([first, second])).toEqual([]);

  const job = await start(ada, 'orders.xlsx', file);
  await expect(job.locator('.state')).toHaveText('Waiting for approval');
  const link = await job.getByRole('link', { name: 'Approval link' }).getAttribute('href');
  const bram = await open('bram', link);
  await bram.locator('#jobs li').getByRole('button', { name: 'Approve' }).click();
  await expect(job.locator('.result')).toHaveText('2 imported, 1 not imported.', { timeout: 60_000 });
  expect((await ordersWith([first, second])).map((order) => order.smp_total).sort()).toEqual([5, 6.25]);
});

test('a rejected import writes nothing and says why @every-browser', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const number = orderNumber();
  const job = await start(ada, 'orders.csv', Buffer.from(`${number};1\n`));
  await expect(job.locator('.state')).toHaveText('Waiting for approval');
  const bram = await open('bram', await job.getByRole('link', { name: 'Approval link' }).getAttribute('href'));
  const asked = bram.locator(`#jobs li[data-job="${await job.getAttribute('data-job')}"]`);
  await asked.getByRole('button', { name: 'Reject' }).click();
  for (const entry of [job, asked]) {
    await expect(entry.locator('.state')).toHaveText('Failed', { timeout: 30_000 });
    await expect(entry.locator('.message')).toContainText('The import was not approved.');
  }
  expect(await ordersWith([number])).toEqual([]);
});

test('the one who started an import stops it while it waits, and a reload finds it stopped @every-browser', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const number = orderNumber();
  const job = await start(ada, 'orders.csv', Buffer.from(`${number};1\n`));
  await expect(job.locator('.state')).toHaveText('Waiting for approval');
  const id = await job.getAttribute('data-job');
  await job.getByRole('button', { name: 'Stop' }).click();
  await expect(job.locator('.state')).toHaveText('Stopped');
  const next = await start(ada, 'orders.csv', Buffer.from(`${orderNumber()};1\n`));
  const newer = await next.getAttribute('data-job');
  await next.getByRole('button', { name: 'Stop' }).click();
  await expect(next.locator('.state')).toHaveText('Stopped');
  const sent = calls(ada);
  await ada.reload();
  await expect(ada.locator(`#jobs li[data-job="${id}"] .state`)).toHaveText('Stopped');
  // The list says all about an import that has ended. A page that reads each one again meets the limit for calls.
  expect(sent.filter((call) => call.method === 'GET' && (call.url.endsWith(id) || call.url.endsWith(newer)))).toEqual([]);
  // The newest import stays at the top, also when the page reads the list again.
  const shown = await ada.locator('#jobs li').evaluateAll((items) => items.map((item) => item.dataset.job));
  expect(shown.slice(0, 2)).toEqual([newer, id]);
  expect(await ordersWith([number])).toEqual([]);
});

test('an import goes on when its page is closed, and another visit finds it', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const number = orderNumber();
  const job = await start(ada, 'orders.csv', Buffer.from(`${number};1\n`));
  await expect(job.locator('.state')).toHaveText('Waiting for approval');
  const id = await job.getAttribute('data-job');
  const link = await job.getByRole('link', { name: 'Approval link' }).getAttribute('href');
  const context = ada.context();
  await ada.close();
  const bram = await open('bram', link);
  await bram.locator('#jobs li').getByRole('button', { name: 'Approve' }).click();
  await expect(bram.locator('#jobs li .state')).toHaveText('Finished', { timeout: 60_000 });
  const again = await open(null, '/orders', { context });
  // From the list alone, with the result.
  await expect(again.locator(`#jobs li[data-job="${id}"] .result`)).toHaveText('1 imported, 0 not imported.');
  expect(await ordersWith([number])).toHaveLength(1);
});

test('the approval view identifies the request and offers no unusable import controls', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const own = await start(ada, 'orders.csv', Buffer.from(`${orderNumber()};1\n`));
  await expect(own.locator('.state')).toHaveText('Waiting for approval');
  const id = await own.getAttribute('data-job');
  await ada.evaluate(() => {
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: async value => { window.copied = value; } } });
  });
  await own.getByRole('button', { name: 'Copy link' }).click();
  await expect(own.locator('.message')).toHaveText('Approval link copied.');
  expect(await ada.evaluate(() => window.copied)).toBe(`${portals.customers}/orders?job=${id}`);
  const bram = await open('bram', `/orders?job=${id}`);
  const request = bram.locator(`#jobs li[data-job="${id}"]`);
  await expect(request.getByRole('button', { name: 'Approve' })).toBeVisible();
  await expect.soft(bram.locator('#import-form')).toBeHidden();
  await expect.soft(request.getByRole('progressbar')).toBeHidden();
  await expect.soft(request.getByRole('button', { name: 'Stop' })).toBeHidden();
  await expect.soft(request).toContainText(id.slice(-8).toUpperCase());
  await own.getByRole('button', { name: 'Stop' }).click();
  await expect(request.locator('.state')).toHaveText('Stopped');
});

test('the order form still works when the import history cannot load', async ({ open }) => {
  const page = await open('ada');
  await page.route(`${backend}/**/jobs`, async route => {
    if (route.request().method() === 'GET') await route.fulfill({ response: await route.fetch(), status: 403, json: { code: 'denied' } });
    else await route.fallback();
  });
  await page.goto(portals.customers + '/orders');
  await expect(page.locator('#jobs-message')).toHaveText('We could not load your import history. Reload the page to try again.');
  await expect(page.getByLabel('Account').locator('option').filter({ hasText: /^Fernhollow North$/ })).toHaveCount(1);
  await expect(page.getByRole('button', { name: 'Start the import' })).toBeEnabled();
});
