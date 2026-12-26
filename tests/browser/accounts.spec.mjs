import { accountId } from '../../samples/environment/mirage/model.mjs';
import { expect, orderNumberFile, test } from './pw.mjs';

test('both forms reach the 101st account on demand and keep the choice across searches', async ({ open }) => {
  const page = await open('ada', '/cases', { viewport: { width: 360, height: 740 } });
  const first = Array.from({ length: 100 }, (_, i) => ({ accountid: accountId(100 + i), name: 'Branch' }));
  first[1].accountid = accountId(100 + 2 ** 32);
  const last = { accountid: accountId(2), name: 'Branch' };
  const calls = [];
  await page.route('**/operations/account.list', async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    const input = route.request().postDataJSON();
    calls.push(input);
    if (input.search === 'Unavailable') return route.fulfill({ status: 400, json: { code: 'invalid' } });
    const json = input.search ? { items: [] } : input.page === 'next' ? { items: [last] } : { items: first, nextToken: 'next' };
    await route.fulfill({ json });
  });

  async function choose() {
    const select = page.locator('select[name=account]');
    const next = page.getByRole('button', { name: 'Next accounts' });
    await expect(next).toBeVisible();
    expect(calls).toHaveLength(1);
    const labels = await select.locator('option').allTextContents();
    expect(new Set(labels).size).toBe(labels.length);
    expect(labels.every(label => label.length < 30)).toBe(true);
    await select.selectOption(first[0].accountid);
    await next.press('Enter');
    await expect(select.locator(`option[value="${last.accountid}"]`)).toHaveCount(1);
    await expect(select).toHaveValue(first[0].accountid);
    await select.selectOption(last.accountid);
    expect(calls[1].page).toBe('next');
    await page.getByRole('button', { name: 'Previous accounts' }).click();
    await expect(next).toBeVisible();
    await expect(select).toHaveValue(last.accountid);
    expect(calls[2].page).toBeFalsy();
    const search = page.getByRole('searchbox', { name: 'Find an account' });
    await search.fill('Missing');
    await search.press('Enter');
    await expect(page.getByText('No matching accounts.', { exact: true })).toBeVisible();
    await expect(select).toHaveValue(last.accountid);
    expect(calls[3].search).toBe('Missing');
    expect(calls[3].page).toBeFalsy();
    await search.fill('Unavailable');
    await search.press('Enter');
    await expect(page.getByText('Please check your input.')).toBeVisible();
    await expect(select).toHaveValue(last.accountid);
    await page.getByRole('button', { name: 'Clear', exact: true }).click();
    await expect(next).toBeVisible();
    await expect(select).toHaveValue(last.accountid);
    expect(calls).toHaveLength(6);
    expect(await select.evaluate(node => node.form.scrollWidth <= node.form.clientWidth)).toBe(true);
  }

  await page.getByRole('button', { name: 'New case' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Title', { exact: true }).fill('Branch service');
  await choose();
  const creation = page.waitForRequest('**/operations/case.create-for-account');
  await dialog.getByRole('button', { name: 'Save' }).click();
  expect((await creation).postDataJSON().accountId).toBe(last.accountid);
  await expect(dialog.locator('#case-heading')).toHaveText(/^Case W-/);
  await expect(page.locator('#account-pages')).toBeHidden();

  calls.length = 0;
  await page.goto(new URL('/orders', page.url()).href);
  await page.getByLabel('File', { exact: true }).setInputFiles(orderNumberFile());
  await page.getByLabel('Only check the file').check();
  await choose();
  const submitted = page.waitForResponse(response => response.request().method() === 'POST' && response.url().endsWith('/jobs/orders.import'));
  await page.getByRole('button', { name: 'Check the file' }).click();
  const response = await submitted;
  const request = response.request();
  const form = await new Response(request.postDataBuffer(), { headers: { 'content-type': request.headers()['content-type'] } }).formData();
  expect(JSON.parse(await form.get('input').text())).toEqual({ accountId: last.accountid, dryRun: true });
  await expect(page.locator('#import-message')).toHaveText('File check started. No orders will be added.');
  const { id } = await response.json();
  const check = page.locator(`#jobs li[data-job="${id}"]`);
  await expect(check.locator('.state')).toHaveText('Finished', { timeout: 60_000 });
  const result = '1 row checked. 0 invalid or duplicate rows. No orders added.';
  await expect(check.locator('.result')).toHaveText(result);
  await page.reload();
  await expect(check.locator('.job-number')).toHaveText(/^File check #[A-F0-9]{8}$/);
  await expect(check.locator('.result')).toHaveText(result);
});
