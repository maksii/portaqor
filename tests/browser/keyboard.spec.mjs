// The keyboard on the case and order pages: focus stays where the visitor works, and the list misses no change.
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { orderNumber, rows, unique, update } from './data.mjs';
import { backend, expect, test } from './pw.mjs';

test('the keyboard keeps its place through saving, files and changes of others', async ({ open }) => {
  const page = await open('ada');
  const press = async (control) => { await control.focus(); await page.keyboard.press('Enter'); };
  const inBody = () => page.evaluate(() => document.activeElement === document.body);
  const row = page.locator('#cases tr').filter({ hasText: 'C-1002' });
  const opener = row.getByRole('button');
  await press(opener);
  const dialog = page.getByRole('dialog');
  const title = dialog.getByLabel('Title', { exact: true });
  await expect(title).not.toHaveValue('');
  const before = await title.inputValue();

  try {
    await title.fill(`${before} (keyboard)`);
    const save = dialog.getByRole('button', { name: 'Save' });
    await press(save);
    await expect(dialog.locator('#case-message')).toHaveText('Saved.');
    await expect(save).toBeFocused();

    // The list was built again while the dialog was open, with the button that opened it.
    await expect(row).toContainText('(keyboard)');
    await page.keyboard.press('Escape');
    await expect(opener).toBeFocused();

    // Files on a case of the visitor's own, the only kind that takes them.
    await press(page.locator('#cases tr').filter({ hasText: 'C-1001' }).getByRole('button'));
    const name = `keys-${unique()}.txt`;
    await dialog.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'text/plain', buffer: Buffer.from('keys') });
    const upload = dialog.getByRole('button', { name: 'Upload' });
    await press(upload);
    await expect(dialog.locator('#file-message')).toHaveText('Uploaded.');
    await expect(upload).toBeFocused();

    page.once('dialog', (prompt) => prompt.accept());
    await press(dialog.getByRole('button', { name: `Delete ${name}` }));
    await expect(dialog.locator('#files li').filter({ hasText: name })).toHaveCount(0);
    expect(await inBody(), 'focus after a delete').toBe(false);
    await page.keyboard.press('Escape');
    await opener.focus();

    await update(`smp_cases(${caseId(2)})`, { smp_title: `${before} (by staff)` });
    await expect(row).toContainText('(by staff)', { timeout: 30_000 });
    await expect(opener).toBeFocused();
  } finally {
    await update(`smp_cases(${caseId(2)})`, { smp_title: before });
  }
});

test('a change between the list and the start of the stream is shown', async ({ open }) => {
  const id = caseId(7);
  const [{ smp_title: before }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${id}`);
  // Another window, whose stream is open, tells when the event of the change has gone out.
  const witness = await open('ada');
  const seen = witness.locator('#cases tr').filter({ hasText: 'C-1007' });
  await expect(seen).toContainText(before);
  const page = await open('ada', '/orders');
  // The stream is held back until the list has been read and the case has changed.
  let release;
  const held = new Promise((resolve) => { release = resolve; });
  await page.route(`${backend}/**/events`, async (route) => { await held; await route.continue(); });
  await page.goto(new URL('/cases', page.url()).href);
  const row = page.locator('#cases tr').filter({ hasText: 'C-1007' });
  await expect(row).toContainText(before);
  try {
    await update(`smp_cases(${id})`, { smp_title: 'Changed before the stream' });
    await expect(seen).toContainText('Changed before the stream', { timeout: 30_000 });
    release();
    await expect(row).toContainText('Changed before the stream', { timeout: 15_000 });
  } finally {
    release();
    await update(`smp_cases(${id})`, { smp_title: before });
  }
});

test('starting and answering an import keeps the keyboard on the page', async ({ open }) => {
  const ada = await open('ada', '/orders');
  await ada.getByLabel('Account').selectOption({ label: 'Fernhollow North' });
  await ada.getByLabel('File', { exact: true }).setInputFiles({ name: 'orders.csv', mimeType: 'text/csv', buffer: Buffer.from(`${orderNumber()};1\n`) });
  const start = ada.getByRole('button', { name: 'Start the import' });
  await start.focus();
  await ada.keyboard.press('Enter');
  await expect(ada.locator('#import-message')).toHaveText('The import has started. You may close this page.');
  await expect(start).toBeFocused();
  const own = ada.locator('#jobs li').first();
  await expect(own.locator('.state')).toHaveText('Waiting for approval');
  // A screen reader hears the state of an import that runs.
  await expect(own.getByRole('status').filter({ hasText: 'Waiting for approval' })).toBeVisible();

  const bram = await open('bram', `/orders?job=${await own.getAttribute('data-job')}`);
  const asked = bram.locator(`#jobs li[data-job="${await own.getAttribute('data-job')}"]`);
  await asked.getByRole('button', { name: 'Approve' }).focus();
  await bram.keyboard.press('Enter');
  await expect(asked.getByRole('button', { name: 'Approve' })).toBeHidden();
  await expect(asked).toBeFocused();
});

test('nothing that is typed while a case is on its way is lost', async ({ open }) => {
  const page = await open('ada');
  // Holds back the calls with this text until the test lets them go.
  const hold = async (part) => {
    let release;
    const held = new Promise((resolve) => { release = resolve; });
    await page.route(`${backend}/**/operations/**`, async (route) => {
      if ((route.request().postData() ?? '').includes(part)) await held;
      await route.fallback();
    });
    return release;
  };
  const loaded = await hold(caseId(1));
  await page.locator('#cases tr').filter({ hasText: 'C-1001' }).getByRole('button').click();
  const dialog = page.getByRole('dialog');
  const title = dialog.getByLabel('Title', { exact: true });
  await expect(title).not.toBeEditable();
  loaded();
  await expect(title).toBeEditable();

  const sent = await hold('"text":"first ');
  const comment = dialog.getByLabel('Comment', { exact: true });
  await comment.fill(`first ${unique()}`);
  await dialog.getByRole('button', { name: 'Send' }).click();
  await comment.fill('the next one');
  const answered = page.waitForResponse((response) => response.url().endsWith('/operations/case.comment') && response.request().method() === 'POST');
  sent();
  await answered;
  await expect(dialog.getByRole('button', { name: 'Send' })).not.toHaveAttribute('aria-disabled');
  await expect(comment).toHaveValue('the next one');
});

test('"Show more" leaves the keyboard on the list when it goes away', async ({ open }) => {
  const page = await open('ada', '/orders');
  // The sample data fills one page, so the first answer is made to say that there is another.
  let first = true;
  await page.route(`${backend}/**/operations/case.list`, async (route) => {
    if (route.request().method() !== 'POST' || !first) return route.fallback();
    first = false;
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...(await response.json()), items: [], nextToken: 'more' } });
  });
  await page.goto(new URL('/cases', page.url()).href);
  const more = page.getByRole('button', { name: 'Show more' });
  await more.focus();
  await page.keyboard.press('Enter');
  await expect(more).toBeHidden();
  await expect(page.locator('#cases button').last()).toBeFocused();
});

test('a search stays live when somebody changes a case while its answer is on the way', async ({ open }) => {
  const [{ smp_title: first }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${caseId(1)}`);
  const [{ smp_title: second }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${caseId(2)}`);
  const page = await open('ada');
  const list = page.locator('#cases tr');
  await expect(list.filter({ hasText: 'C-1002' })).toBeVisible();
  // The stream has opened and the list is read once more, else that read would be taken for the one of the search.
  await page.waitForTimeout(3000);
  // Each read of the search waits for its own release.
  const reads = [];
  await page.route(`${backend}/**/operations/case.list`, async (route) => {
    if (route.request().method() !== 'POST' || !route.request().postData().includes(first)) return route.fallback();
    await new Promise((release) => reads.push(release));
    await route.fallback();
  });
  const search = page.locator('#search input[name=search]');
  try {
    await search.fill(first);
    await search.press('Enter');
    await expect.poll(() => reads.length).toBe(1);
    // The list that is still followed asks for the newest, before the search has its answer.
    await update(`smp_cases(${caseId(2)})`, { smp_title: `${second} (meanwhile)` });
    await expect.poll(() => reads.length, { timeout: 30_000 }).toBe(2);
    const answered = page.waitForResponse((response) => response.url().endsWith('/operations/case.list') && response.request().method() === 'POST');
    reads[0]();
    await answered;
    // Whatever the search asks from now on goes through at once.
    await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 500)));
    reads[1]();
    await page.unroute(`${backend}/**/operations/case.list`);
    await expect(list.filter({ hasText: 'C-1002' })).toHaveCount(0);
    await update(`smp_cases(${caseId(1)})`, { smp_title: `${first} (live)` });
    await expect(list.filter({ hasText: 'C-1001' })).toContainText('(live)', { timeout: 30_000 });
  } finally {
    await update(`smp_cases(${caseId(1)})`, { smp_title: first });
    await update(`smp_cases(${caseId(2)})`, { smp_title: second });
  }
});

test('a live refresh follows the new row that replaces one leaving the page', async ({ open }) => {
  const page = await open('ada', '/orders');
  const titles = await rows(`smp_cases?$select=smp_title,smp_caseid&$filter=smp_caseid eq ${caseId(1)} or smp_caseid eq ${caseId(2)}`);
  const title = (number) => titles.find((row) => row.smp_caseid === caseId(number)).smp_title;
  const rename = (number, text) => update(`smp_cases(${caseId(number)})`, { smp_title: text });
  // Give this fixture a one-row page. The first case leaves the result when renamed.
  const followed = [];
  page.on('request', (request) => {
    if (request.method() === 'POST' && request.url().endsWith('/events')) followed.push(request.postDataJSON().scopes);
  });
  const removed = unique(), replacement = unique();
  let reads = 0;
  await page.route(`${backend}/**/operations/case.list`, async (route) => {
    if (route.request().method() !== 'POST') return route.fallback();
    const response = await route.fetch();
    const answer = await response.json();
    const items = answer.items.filter((row) => ['C-1001', 'C-1002'].includes(row.smp_number) && row.smp_title !== removed);
    await route.fulfill({ response, json: { ...answer, items: items.slice(0, 1), nextToken: null } });
    reads++;
  });
  await page.goto(new URL('/cases', page.url()).href);
  const button = page.locator('#cases button');
  await expect(button).toHaveText(title(1));
  // The second read follows the first scope grant.
  await expect.poll(() => reads).toBeGreaterThanOrEqual(2);
  await button.focus();
  try {
    await rename(1, removed);
    await expect(button).toHaveText(title(2), { timeout: 30_000 });
    await expect(button).toBeFocused();
    await expect.poll(() => followed.at(-1)).toEqual([{ name: 'case', key: caseId(2) }]);
    await rename(2, replacement);
    await expect(button).toHaveText(replacement, { timeout: 30_000 });
    await expect(button).toBeFocused();
  } finally {
    await rename(1, title(1));
    await rename(2, title(2));
  }
});
