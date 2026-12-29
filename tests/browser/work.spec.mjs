// The work of the case pages: a double click, two people who change the same case, files, a talk, and the notes on the portal.
import { text } from 'node:stream/consumers';
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { rows, unique } from './data.mjs';
import { backend, expect, openCase, scan, test } from './pw.mjs';

/**
 * Holds back the calls that the text is in, like a slow connection. `release` lets them go and resolves when the page has had their answers.
 */
async function hold(page, text) {
  let open;
  const gate = new Promise((resolve) => (open = resolve));
  const held = [];
  await page.route(`${backend}/**/operations/*`, async (route) => {
    if (!route.request().postData()?.includes(text)) return route.continue();
    const answered = Promise.withResolvers();
    held.push(answered.promise);
    await gate;
    const response = await route.fetch();
    await route.fulfill({ response });
    answered.resolve();
  });
  return {
    held: () => held.length,
    release: async () => {
      open();
      await Promise.all(held);
      // The page reads the answer and shows it, or drops it, in the tasks that follow.
      await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 500)));
    },
  };
}

test('a new case keeps the submitted values until the reply and allows corrections after refusal', async ({ open }) => {
  const page = await open('ada');
  const gate = Promise.withResolvers();
  await page.route('**/operations/case.create-for-account', async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    await gate.promise;
    await route.fulfill({ status: 403, json: { code: 'denied' } });
  });
  await page.getByRole('button', { name: 'New case' }).click();
  const dialog = page.getByRole('dialog');
  const account = dialog.getByLabel('Share with account');
  const title = dialog.getByLabel('Title', { exact: true });
  const description = dialog.getByLabel('Description');
  const [selected] = await account.selectOption({ label: 'Fernhollow North' });
  await title.fill('Valve');
  await description.fill('Dripping');
  await dialog.getByRole('button', { name: 'Save' }).press('Enter');
  await expect(dialog.locator('#case-message')).toHaveText('Saving…');
  expect.soft(await title.isEditable()).toBe(false);
  expect.soft(await description.isEditable()).toBe(false);
  expect.soft(await account.isDisabled()).toBe(true);
  gate.resolve();
  await expect(dialog.locator('#case-message')).toContainText('permission');
  await expect(title).toBeEditable();
  await expect(title).toHaveValue('Valve');
  await expect(description).toBeEditable();
  await expect(description).toHaveValue('Dripping');
  await expect(account).toBeEnabled();
  await expect(account).toHaveValue(selected);
});

test('an account case can be created, edited and deleted after confirmation', async ({ open }) => {
  const page = await open('ada');
  const name = `Valve ${unique()}`;
  await page.getByRole('button', { name: 'New case' }).click();
  const dialog = page.getByRole('dialog');
  const remove = dialog.getByRole('button', { name: 'Delete case' });
  await expect(remove).toBeHidden();
  await dialog.getByLabel('Share with account').selectOption({ label: 'Fernhollow North' });
  await dialog.getByLabel('Title', { exact: true }).fill(name);
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog.locator('#case-heading')).toHaveText(/^Case W-/);
  const number = (await dialog.locator('#case-heading').innerText()).slice('Case '.length);
  const lookup = () => rows(`smp_cases?$select=smp_title,smp_description&$filter=smp_number eq '${number}'`);
  await expect(dialog.getByLabel('Title', { exact: true })).toHaveValue(name);
  await expect(dialog.getByText('No files to show.')).toBeVisible();
  await expect(dialog.getByText('No comments to show.')).toBeVisible();

  const viewer = await open('bram');
  const other = await openCase(viewer, number);
  viewer.once('dialog', (prompt) => prompt.accept());
  await other.getByRole('button', { name: 'Delete case' }).click();
  await expect(other.locator('#case-message')).toHaveText('This item is unavailable or you do not have permission to continue.');
  const second = await open('ada');
  const stale = await openCase(second, number);
  await stale.getByLabel('Description').fill('Unsaved');
  await dialog.getByLabel('Description').fill('Updated');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(dialog.locator('#case-message')).toHaveText('Saved.');
  await expect(other.getByLabel('Description')).toHaveValue('Updated');
  await expect(stale.locator('#case-message')).toHaveText('Someone else updated this case. Your changes are still here, unsaved.');
  second.once('dialog', (prompt) => prompt.accept());
  await stale.getByRole('button', { name: 'Delete case' }).click();
  await expect(stale.locator('#case-message')).toHaveText('Someone else made a change. Copy any unsaved text, then close and reopen this item.');
  await expect(stale.getByLabel('Description')).toHaveValue('Unsaved');
  await stale.getByRole('button', { name: 'Close' }).click();
  page.once('dialog', (prompt) => prompt.dismiss());
  await remove.click();
  await expect(dialog).toBeVisible();
  expect(await lookup()).toMatchObject([{ smp_title: name, smp_description: 'Updated' }]);

  page.once('dialog', (prompt) => prompt.accept());
  await remove.click();
  await expect(dialog).toBeHidden();
  await expect(page.locator('#cases tr').filter({ hasText: number })).toHaveCount(0);
  await expect(other).toBeHidden();
  await expect(viewer.locator('#cases tr').filter({ hasText: number })).toHaveCount(0);
  expect(await lookup()).toHaveLength(0);
});

test('a double click does the work once @every-browser', async ({ open }) => {
  const page = await open('ada');
  const title = `Double click ${unique()}`;
  await page.getByRole('button', { name: 'New case' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Title', { exact: true }).fill(title);
  await dialog.getByRole('button', { name: 'Save' }).dblclick();
  await expect(dialog.getByRole('heading', { level: 2 })).toHaveText(/^Case W-/);
  expect(await rows(`smp_cases?$select=smp_title&$filter=smp_title eq '${title}'`)).toHaveLength(1);

  const comment = `Once ${unique()}`;
  await dialog.getByLabel('Comment', { exact: true }).fill(comment);
  await dialog.getByRole('button', { name: 'Send' }).dblclick();
  await expect(dialog.locator('#comments li').filter({ hasText: comment })).toHaveCount(1);
  expect(await rows(`smp_comments?$select=smp_text&$filter=smp_text eq '${comment}'`)).toHaveLength(1);

  const name = `once-${unique()}.txt`;
  await dialog.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'text/plain', buffer: Buffer.from('once') });
  await dialog.getByRole('button', { name: 'Upload' }).dblclick();
  await expect(dialog.getByRole('status').filter({ hasText: 'Uploaded.' })).toBeVisible();
  await expect(dialog.locator('#files li')).toHaveCount(1);
});

test('the second of two changes of one case is a conflict, not an overwrite @every-browser', async ({ open }) => {
  const [first, second] = [await open('ada'), await open('ada')];
  const a = await openCase(first, 'C-1002');
  const b = await openCase(second, 'C-1002');
  await expect(b.getByLabel('Title', { exact: true })).not.toHaveValue('');
  const title = await a.getByLabel('Title', { exact: true }).inputValue();
  await b.getByLabel('Title', { exact: true }).fill(`${title} (second)`);
  await a.getByLabel('Title', { exact: true }).fill(`${title} (first)`);
  await a.getByRole('button', { name: 'Save' }).click();
  await expect(a.locator('#case-message')).toHaveText('Saved.');

  // The other page hears of the change and keeps what its visitor has typed.
  await expect(b.locator('#case-message')).toHaveText('Someone else updated this case. Your changes are still here, unsaved.');
  await expect(b.getByLabel('Title', { exact: true })).toHaveValue(`${title} (second)`);
  await b.getByRole('button', { name: 'Save' }).click();
  await expect(b.locator('#case-message')).toHaveText('Someone else made a change. Copy any unsaved text, then close and reopen this item.');
  const [row] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${caseId(2)}`);
  expect(row.smp_title).toBe(`${title} (first)`);

  await b.getByRole('button', { name: 'Close' }).click();
  await expect((await openCase(second, 'C-1002')).getByLabel('Title', { exact: true })).toHaveValue(`${title} (first)`);
});

test('files are saved by the browser, never shown, and deleted by their owner only @every-browser', async ({ open }) => {
  const page = await open('ada');
  const dialog = await openCase(page, 'C-1001');
  const viewer = await openCase(await open('ada'), 'C-1001');
  await expect(viewer.locator('#files li').filter({ hasText: 'answer.txt' })).toBeVisible();
  const id = unique();
  const otherCopy = viewer.locator('#files li').filter({ hasText: id });
  const name = `quotes "a" and é ${id}.txt`;
  const content = `<script>window.parent.document.title = 'ran'</script> ${id}`;
  await dialog.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'text/html', buffer: Buffer.from(content) });
  await dialog.getByRole('button', { name: 'Upload' }).click();
  await expect(dialog.getByRole('status').filter({ hasText: 'Uploaded.' })).toBeVisible();
  // The other tab learns that the case changed and reads the list with the same note permissions.
  await expect(otherCopy).toBeVisible();
  await expect(otherCopy.getByRole('button', { name: /^Delete/ })).toHaveCount(1);
  await expect(viewer.locator('#files li').filter({ hasText: 'private-bram.txt' })).toHaveCount(0);

  const address = page.url();
  const download = page.waitForEvent('download');
  const answered = page.waitForResponse((response) => response.url().endsWith('/operations/case.files.download') && response.request().method() === 'POST');
  await dialog.locator('#files li').filter({ hasText: id }).getByRole('button').first().click();
  const headers = (await answered).headers();
  expect(headers['content-disposition']).toMatch(/^attachment;/);
  expect(headers['x-content-type-options']).toBe('nosniff');
  const saved = await download;
  expect(saved.suggestedFilename()).toContain(`é ${id}.txt`);
  expect(await text(await saved.createReadStream())).toBe(content);
  expect(page.url()).toBe(address);
  expect(await page.title()).not.toBe('ran');

  // A note that staff made has no delete button: nobody on the portal owns it.
  await expect(dialog.locator('#files li').filter({ hasText: 'answer.txt' }).getByRole('button')).toHaveCount(1);
  const own = dialog.locator('#files li').filter({ hasText: id });
  const remove = own.getByRole('button', { name: /^Delete/ });
  // A multipart upload can store each quote as %22. Confirm exactly the name shown to the visitor.
  const displayed = await own.getByRole('button').first().textContent();
  expect([name, name.replaceAll('"', '%22')]).toContain(displayed);
  let confirmation;
  page.once('dialog', async (prompt) => {
    confirmation = prompt.message();
    await prompt.dismiss();
  });
  await remove.click();
  expect(confirmation).toBe(`Delete “${displayed}” from this case? This cannot be undone.`);
  await expect(own).toBeVisible();
  page.once('dialog', (prompt) => prompt.accept());
  await remove.click();
  await expect(dialog.locator('#file-message')).toHaveText('Deleted.');
  await expect(own).toHaveCount(0);
  await expect(otherCopy).toHaveCount(0);

  await dialog.getByLabel('File', { exact: true }).setInputFiles({ name: `page-${id}.html`, mimeType: 'text/html', buffer: Buffer.from(content) });
  await dialog.getByRole('button', { name: 'Upload' }).click();
  await expect(dialog.locator('#file-message')).not.toHaveText(/Uploading|Uploaded/);
  await expect(dialog.locator('#file-message')).not.toHaveText('');
  await dialog.getByLabel('File', { exact: true }).setInputFiles({ name: `large-${id}.txt`, mimeType: 'text/plain', buffer: Buffer.alloc(6 * 1024 * 1024, 'x') });
  await dialog.getByRole('button', { name: 'Upload' }).click();
  await expect(dialog.locator('#file-message')).toHaveText('The file is too large.');
  await expect(dialog.locator('#files li').filter({ hasText: id })).toHaveCount(0);
});

test('a failed refresh after sending a comment is separate from the successful send', async ({ open }) => {
  const page = await open('ada', '/cases', { viewport: { width: 320, height: 568 } });
  const dialog = await openCase(page, 'C-1001');
  await expect(dialog.locator('#comments li').first()).toBeVisible();
  const read = '**/operations/case.comments';
  await page.route(read, async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    await route.fulfill({ response: await route.fetch(), status: 500, json: { code: 'failed', reference: 'TEST-READ' } });
  });
  const comment = `Still waiting ${unique()}`;
  await dialog.getByLabel('Comment', { exact: true }).fill(comment);
  const send = dialog.getByRole('button', { name: 'Send' });
  await send.press('Enter');
  await expect(send).not.toHaveAttribute('aria-disabled');
  await expect(dialog.locator('#comment-message')).toHaveText('Comment sent.');
  await expect(dialog.getByRole('status').filter({ hasText: 'TEST-READ' })).toContainText('comments');
  await expect(dialog.locator('#comment-message')).toBeInViewport({ ratio: 1 });
  await expect(dialog.getByRole('status').filter({ hasText: 'TEST-READ' })).toBeInViewport({ ratio: 1 });
  await expect(send).toBeInViewport({ ratio: 1 });
  await expect(send).toBeFocused();
  for (const colorScheme of ['light', 'dark']) {
    await page.emulateMedia({ colorScheme });
    await page.screenshot({ path: test.info().outputPath(`comment-refresh-${colorScheme}-320.png`) });
    expect(await scan(page)).toEqual([]);
  }
  await page.unroute(read);
  await page.keyboard.press('Escape');
  await openCase(page, 'C-1001');
  await expect(dialog.locator('#comments li').filter({ hasText: comment })).toHaveCount(1);
  await expect(dialog).not.toContainText('TEST-READ');
});

test('a reply during refresh leaves the sent comment confirmed even if the next read fails @every-browser', async ({ open }) => {
  const page = await open('ada', '/cases', { viewport: { width: 320, height: 568 } });
  const ada = await openCase(page, 'C-1002');
  const bram = await openCase(await open('bram'), 'C-1002');
  await expect(ada.locator('#comments li').first()).toBeVisible();
  const first = Promise.withResolvers(), latest = Promise.withResolvers();
  let reads = 0, replying = false;
  await page.route('**/operations/case.comments', async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    const gate = replying ? latest : first;
    reads++;
    const response = await route.fetch();
    await gate.promise;
    if (gate === first) return route.fulfill({ response });
    await route.fulfill({ response, status: 500, json: { code: 'failed', reference: 'TEST-LIVE' } });
  });

  const comment = `Question ${unique()}`;
  const send = ada.getByRole('button', { name: 'Send' });
  await ada.getByLabel('Comment', { exact: true }).fill(comment);
  await send.press('Enter');
  await expect(ada.getByLabel('Comment', { exact: true })).toHaveValue('');
  await expect(bram.locator('#comments')).toContainText(comment);
  await expect.poll(() => reads).toBeGreaterThan(0);

  // Keep the newer read pending when the now stale answer arrives.
  const before = reads;
  replying = true;
  await bram.getByLabel('Comment', { exact: true }).fill(`Reply ${unique()}`);
  await bram.getByRole('button', { name: 'Send' }).click();
  await expect.poll(() => reads).toBeGreaterThan(before);
  const stale = page.waitForResponse(response => response.url().endsWith('/operations/case.comments') && response.request().method() === 'POST');
  first.resolve();
  await (await stale).finished();
  await expect(send).not.toHaveAttribute('aria-disabled');
  await expect(ada.locator('#comment-message')).toHaveText('Comment sent.');
  latest.resolve();
  await expect(ada.locator('#comments-read')).toContainText('TEST-LIVE');
  await expect(ada.locator('#comments')).not.toContainText(comment);
  await expect(ada.locator('#comment-message')).toHaveText('Comment sent.');
  await expect(ada.locator('#comment-message')).toBeInViewport({ ratio: 1 });
  await expect(ada.locator('#comments-read')).toBeInViewport({ ratio: 1 });
  await expect(send).toBeFocused();
});

test('two people talk about a case and see each other at once @every-browser', async ({ open }) => {
  const ada = await openCase(await open('ada'), 'C-1002');
  const bram = await openCase(await open('bram'), 'C-1002');
  const [question, answer] = [`Is the valve fixed? ${unique()}`, `Not yet. ${unique()}`];
  await expect(ada.locator('#comments li').first()).toBeVisible();
  await expect(bram.locator('#comments li').first()).toBeVisible();

  await ada.getByLabel('Comment', { exact: true }).fill(question);
  await ada.getByRole('button', { name: 'Send' }).click();
  const heard = bram.locator('#comments li').filter({ hasText: question });
  await expect(heard).toHaveText(new RegExp('^Ada '), { timeout: 10_000 });
  await expect(heard).not.toHaveClass(/mine/);
  await expect(ada.locator('#comments li').filter({ hasText: question })).toHaveClass('mine');

  await bram.getByLabel('Comment', { exact: true }).fill(answer);
  await bram.getByRole('button', { name: 'Send' }).click();
  await expect(ada.locator('#comments li').filter({ hasText: answer })).toHaveText(new RegExp('^Bram '), { timeout: 10_000 });
});

test('a file added on the page appears in the notes of the case on the portal @every-browser', async ({ open }) => {
  const page = await open('ada');
  const dialog = await openCase(page, 'C-1001');
  const name = `inspection-${unique()}.txt`, content = `Inspected ${unique()}`;
  await dialog.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'text/plain', buffer: Buffer.from(content) });
  await dialog.getByRole('button', { name: 'Upload' }).click();
  await expect(dialog.getByRole('status').filter({ hasText: 'Uploaded.' })).toBeVisible();

  await dialog.getByRole('link', { name: 'View case notes' }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Notes of case C-1001');
  const note = page.getByRole('link', { name, exact: true });
  await expect(note).toBeVisible();
  // A note of the sample without a date has none, and no separator for it.
  await expect(page.locator('#notes li').filter({ hasText: 'pump.txt' })).toHaveText(/^\s*pump\.txt\s+20 bytes\s*$/);
  // The portal shows each visitor what its own rules give: the private note of another contact stays hidden.
  await expect(page.getByRole('link', { name: 'private-bram.txt' })).toHaveCount(0);
  const answer = await page.request.get(new URL(await note.getAttribute('href'), page.url()).href);
  expect(answer.status()).toBe(200);
  expect(await answer.text()).toBe(content);

  const cleo = await open('cleo', new URL(page.url()).pathname.replace(/\/$/, '') + new URL(page.url()).search);
  await expect(cleo.getByText('This case is unavailable or you do not have permission to view it.')).toBeVisible();
  expect(await cleo.content()).not.toContain(name);
});

test('a case that answers late never shows as the case that is open now', async ({ open }) => {
  const page = await open('ada');
  const slow = await hold(page, caseId(1));
  const dialog = page.getByRole('dialog');
  const row = (number) => page.locator('#cases tr').filter({ hasText: number }).getByRole('button');

  await row('C-1001').click();
  await expect.poll(slow.held).toBeGreaterThanOrEqual(3);
  await page.keyboard.press('Escape');
  await row('C-1002').click();
  await expect(dialog.getByRole('heading', { level: 2 })).toHaveText('Case C-1002');
  const title = dialog.getByLabel('Title', { exact: true });
  await expect(title).not.toHaveValue('');
  const shown = async () => [await title.inputValue(), await dialog.locator('#files').innerText(), await dialog.locator('#comments').innerText()];
  const before = await shown();
  await slow.release();
  await expect(dialog.getByRole('heading', { level: 2 })).toHaveText('Case C-1002');
  expect(await shown()).toEqual(before);
});

test('a case that answers late does not fill the form of a new case', async ({ open }) => {
  const page = await open('ada');
  const slow = await hold(page, caseId(1));
  const dialog = page.getByRole('dialog');
  await page.locator('#cases tr').filter({ hasText: 'C-1001' }).getByRole('button').click();
  await expect.poll(slow.held).toBeGreaterThanOrEqual(3);
  await page.keyboard.press('Escape');
  await page.getByRole('button', { name: 'New case' }).click();
  await slow.release();
  await expect(dialog.getByRole('heading', { level: 2 })).toHaveText('New case');
  await expect(dialog.getByLabel('Title', { exact: true })).toHaveValue('');
  await expect(dialog.locator('#files li, #comments li')).toHaveCount(0);
});

test('a save that answers late leaves the case that was opened meanwhile as the visitor has it', async ({ open }) => {
  const page = await open('ada');
  const dialog = await openCase(page, 'C-1001');
  const field = dialog.getByLabel('Title', { exact: true });
  await expect(field).not.toHaveValue('');
  const slow = await hold(page, `"text":"late `);
  const comment = `late ${unique()}`;
  await dialog.getByLabel('Comment', { exact: true }).fill(comment);
  await dialog.getByRole('button', { name: 'Send' }).click();
  await expect.poll(slow.held).toBe(1);
  await page.keyboard.press('Escape');
  await openCase(page, 'C-1002');
  await dialog.getByLabel('Comment', { exact: true }).fill('not sent yet');
  await slow.release();
  await expect(dialog.getByLabel('Comment', { exact: true })).toHaveValue('not sent yet');
});

test('a search that answers late does not replace the result of a newer one', async ({ open }) => {
  const page = await open('ada', '/orders');
  // The list can be visible before its subscription is ready. Make the search arrive in that gap.
  const stream = Promise.withResolvers();
  await page.route(`${backend}/**/events`, async route => {
    const request = route.request();
    if (request.method() === 'POST' && request.postDataJSON().scopes.some(scope => scope.name === 'case')) await stream.promise;
    await route.continue();
  });
  await page.goto(new URL('/cases', page.url()).href);
  const cases = page.locator('#cases tbody tr, #cases tr').filter({ has: page.getByRole('button') });
  await expect(cases.first()).toBeVisible();
  const slow = await hold(page, 'no such title');
  const search = page.locator('#search input[name=search]');
  await search.fill('no such title');
  await search.press('Enter');
  await expect.poll(slow.held).toBe(1);
  // The ready event reads the submitted filter again. Both answers must be ignored after the next search.
  stream.resolve();
  await expect.poll(slow.held).toBe(2);
  const [{ smp_title }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${caseId(1)}`);
  await search.fill(smp_title);
  await search.press('Enter');
  await expect(page.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
  await expect(page.locator('#cases tr').filter({ hasText: 'C-1002' })).toHaveCount(0);
  // A read that follows would put the newer result back, so what the list showed at any moment is what counts.
  await page.evaluate(() => {
    const message = document.getElementById('list-message');
    window.said = [message.textContent];
    new MutationObserver(() => window.said.push(message.textContent)).observe(message, { childList: true });
  });
  await slow.release();
  expect(slow.held()).toBe(2);
  expect(await page.evaluate(() => window.said.filter(Boolean))).toEqual([]);
  await expect(page.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
});

test('switching cases clears the unsent comment and file selection @every-browser', async ({ open }) => {
  const page = await open('ada');
  const first = await openCase(page, 'C-1001');
  await first.getByLabel('Comment', { exact: true }).fill('Only for the first case');
  await first.getByLabel('File', { exact: true }).setInputFiles({ name: 'first.txt', mimeType: 'text/plain', buffer: Buffer.from('Private') });
  await page.keyboard.press('Escape');
  const next = await openCase(page, 'C-1002');
  await expect.soft(next.getByLabel('Comment', { exact: true })).toHaveValue('');
  await expect.soft(next.getByLabel('File', { exact: true })).toHaveValue('');
});
