// From the first visit to a finished import, on two portals of one Dataverse: what "docker compose up" promises.
import { accountId, caseId } from '../../samples/environment/mirage/model.mjs';
import { ordersWith, orderNumber, rows, update } from './data.mjs';
import { askStatus, calls, choose, expect, portals, startImport, test } from './pw.mjs';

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
  const link = await own.getByRole('link', { name: 'Link for that person' }).getAttribute('href');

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
  await expect(row).toContainText('Case without contact');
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
  await expect(message).toHaveText('No case title contains this.');
  await search('');
  await expect(ada.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
  await expect(message).toBeEmpty();
});
