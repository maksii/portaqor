// Runs the examples of README.md as they are, so that they stay correct.
import { readFile } from 'node:fs/promises';
import { ada, problem } from '../../testing/index.ts';
import { expect, test, version, type Portal } from './portal.ts';

const readme = await readFile(new URL('../../README.md', import.meta.url), 'utf8');

function example(heading: string): string {
  const html = readme.split(`## ${heading}\n`)[1]?.split('\n## ')[0]?.split('```html\n')[1]?.split('```')[0];
  if (!html) {
    throw new Error(`README.md has no example "${heading}".`);
  }
  return html;
}

const hostile = '<img src=x onerror="document.title=1">';

async function openTutorial(portal: Portal) {
  const tutorial = await readFile(new URL('../../../../docs/guides/tutorial.md', import.meta.url), 'utf8');
  const html = tutorial.split('## 7. A page in the portal')[1]?.split('```html')[1]?.split('```')[0];
  if (!html) {
    throw new Error('Step 7 of the tutorial has no page.');
  }
  const { fake } = portal;
  // The simulator serves the client under this name, and the service of the tutorial is at this address.
  fake.pages['/portaqor-client.js'] = fake.pages[`/portaqor-client-${version}.js`]!;
  await portal.open(html.replaceAll('http://127.0.0.1:8100', 'https://api.example.com'), { address: '/my-page' });
}

test('the page of the tutorial lists the cases, follows their changes and asks a visitor to sign in', async ({ page, portal }) => {
  const { fake } = portal;
  const items = [{ id: ada, number: 'C-1001', title: hostile }];
  fake.operations['case.list'] = () => ({ json: { items, nextToken: null } });
  await openTutorial(portal);
  await expect(page.getByRole('listitem')).toHaveText([`C-1001 ${hostile}`]);
  await expect.poll(() => fake.streams.length).toBe(1);
  items[0]!.title = 'Changed by staff';
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('listitem')).toHaveText(['C-1001 Changed by staff']);
  expect(portal.problems).toEqual([]);

  fake.user = null;
  await page.reload();
  await expect(page.getByRole('link', { name: 'Sign in' })).toBeVisible();
});

test('call an operation', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.update'] = () => problem(400, 'invalid');
  await portal.open(example('Call an operation'), { address: `/form?id=${ada}` });
  await page.getByLabel('Title').fill('Pump');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status')).toHaveText('Not saved (invalid).');
  fake.operations['case.update'] = () => ({ json: {} });
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status')).toHaveText('Saved.');
  expect(fake.calls.at(-1)?.json).toEqual({ caseId: ada, title: 'Pump' });
  expect(portal.problems).toEqual([]);
});

test('a second click while a button works sends nothing, and the button keeps the focus', async ({ page, portal }) => {
  const { fake } = portal;
  /** Holds the answers of an operation back until the test lets them go. */
  const held = (name: string) => {
    let release = () => {};
    const answer = new Promise<{ json: object }>(resolve => (release = () => resolve({ json: { items: [] } })));
    fake.operations[name] = () => answer;
    return () => release();
  };
  const clickTwice = async (name: string, address: string) => {
    const button = page.getByRole('button', { name, exact: true });
    await button.focus();
    await page.keyboard.press('Enter');
    await expect.poll(() => fake.callsTo(address).length).toBe(1);
    await page.keyboard.press('Enter');
    await expect(button).toHaveAttribute('aria-disabled', 'true');
    await expect(button).toBeFocused();
    return button;
  };

  let release = held('case.update');
  await portal.open(example('Call an operation'), { address: `/form?id=${ada}` });
  await page.getByLabel('Title').fill('Pump');
  const save = await clickTwice('Save', 'operations/case.update');
  release();
  await expect(save).not.toHaveAttribute('aria-disabled');
  await expect(save).toBeFocused();
  expect(fake.callsTo('operations/case.update')).toHaveLength(1);

  fake.operations['case.files.list'] = () => ({ json: { items: [] } });
  release = held('case.files.upload');
  await portal.open(example('Files of a record'), { address: `/files?id=${ada}` });
  await page.locator('#file').setInputFiles({ name: 'plan.txt', mimeType: 'text/plain', buffer: Buffer.from('plan') });
  const upload = await clickTwice('Upload', 'operations/case.files.upload');
  release();
  await expect(upload).not.toHaveAttribute('aria-disabled');
  await expect(upload).toBeFocused();
  expect(fake.callsTo('operations/case.files.upload')).toHaveLength(1);

  // The job starts at once here. The button stays inactive until it has ended, so no second job starts.
  await portal.open(example('Jobs'));
  await page.locator('#rows').setInputFiles({ name: 'rows.csv', mimeType: 'text/csv', buffer: Buffer.from('a,b') });
  await clickTwice('Import', 'jobs/case.import');
  expect(fake.jobs.size).toBe(1);
  expect(portal.problems).toEqual([]);
});

test('jobs: progress, stop and the end state', async ({ page, portal }) => {
  const { fake } = portal;
  await portal.open(example('Jobs'));
  await page.locator('#rows').setInputFiles({ name: 'rows.csv', mimeType: 'text/csv', buffer: Buffer.from('a,b') });
  await page.getByRole('button', { name: 'Import', exact: true }).click();
  await expect.poll(() => fake.jobs.size).toBe(1);
  const [id] = [...fake.jobs.keys()] as [string];
  await expect.poll(() => fake.streams.length).toBe(1);
  await expect(page.getByRole('status')).toHaveText('Waiting…');
  const running = { id, state: 'running', version: 2, percent: 40, step: hostile };
  fake.jobs.set(id, { ...running, type: 'case.import' });
  fake.lastStream.send('job', running, '2');
  await expect(page.getByRole('status')).toHaveText(hostile);
  await expect(page.locator('#bar')).toHaveJSProperty('value', 40);
  await page.getByRole('button', { name: 'Stop the import' }).click();
  await expect.poll(() => fake.callsTo(`jobs/${id}/cancel`).length).toBe(1);
  fake.jobs.set(id, { id, type: 'case.import', state: 'cancelled', version: 3 });
  fake.lastStream.send('job', { id, state: 'cancelled', version: 3 }, '3');
  await expect(page.getByRole('status')).toHaveText('Import: cancelled');
  await expect(page.getByRole('button', { name: 'Stop the import' })).toBeHidden();
  expect(portal.problems).toEqual([]);
});

test('live updates: the page reads the record again after a change', async ({ page, portal }) => {
  const { fake } = portal;
  let title = hostile;
  fake.operations['case.read'] = () => ({ json: { title } });
  await portal.open(example('Live updates'), { address: `/case?id=${ada}` });
  await expect(page.getByRole('heading')).toHaveText(hostile);
  await expect.poll(() => fake.streams.length).toBe(1);
  title = 'Changed by staff';
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('heading')).toHaveText('Changed by staff');
  expect(portal.problems).toEqual([]);
});

test('files of a record: one upload call, live refresh and download', async ({ page, portal }) => {
  const { fake } = portal;
  const files: { id: string; name: string }[] = [{ id: 'f1', name: hostile }];
  fake.operations['case.files.list'] = () => ({ json: { items: files } });
  fake.operations['case.files.upload'] = () => {
    files.push({ id: 'f2', name: 'plan.txt' });
    return { json: files[1] };
  };
  fake.operations['case.files.download'] = () => ({
    headers: { 'Content-Type': 'text/plain', 'Content-Disposition': 'attachment; filename="plan.txt"' },
    text: 'plan',
  });
  await portal.open(example('Files of a record'), { address: `/files?id=${ada}` });
  await expect(page.getByRole('listitem')).toHaveText([hostile]);
  await page.locator('#file').setInputFiles({ name: 'plan.txt', mimeType: 'text/plain', buffer: Buffer.from('plan') });
  await page.getByRole('button', { name: 'Upload' }).click();
  await expect(page.getByRole('listitem')).toHaveText([hostile, 'plan.txt']);
  await expect(page.getByRole('status')).toHaveText('Uploaded.');
  expect(fake.callsTo('operations/case.files.upload')).toHaveLength(1);
  expect(fake.callsTo('operations/case.announce-files')).toHaveLength(0);
  // Somebody else adds a file.
  await expect.poll(() => fake.streams.length).toBe(1);
  files.push({ id: 'f3', name: 'added.txt' });
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '3');
  await expect(page.getByRole('listitem')).toHaveText([hostile, 'plan.txt', 'added.txt']);
  const saved = page.waitForEvent('download');
  await page.getByRole('button', { name: 'plan.txt' }).click();
  expect((await saved).suggestedFilename()).toBe('plan.txt');
  expect(portal.problems).toEqual([]);
});

test('errors: the page explains the code', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.close'] = () => problem(409, 'conflict');
  await portal.open(example('Errors'), { address: `/case?id=${ada}` });
  await page.getByRole('button', { name: 'Close the case' }).click();
  await expect(page.getByRole('status')).toHaveText('Somebody else has changed this case. Reload the page.');
  fake.operations['case.close'] = () => problem(400, 'invalid', { errors: { reason: [hostile] } });
  await page.getByRole('button', { name: 'Close the case' }).click();
  await expect(page.getByRole('status')).toHaveText(hostile);
  expect(portal.problems).toEqual([]);
});

test('sign-out: a page of a signed-out user offers the sign-in', async ({ page, portal }) => {
  const { fake } = portal;
  fake.user = null;
  await portal.open(example('Sign-out'), { address: '/cases' });
  await page.getByRole('button', { name: 'Show my cases' }).click();
  await expect(page.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/SignIn?returnUrl=%2Fcases');
  expect(portal.problems).toEqual([]);
});

test('the page of the tutorial does not show an answer that comes late as the newest one', async ({ page, portal }) => {
  const { fake } = portal;
  // The page of the tutorial: the read that "onReady" asks for answers after the one of a change.
  const list = (title: string) => ({ items: [{ id: ada, number: 'C-1001', title }], nextToken: null });
  let letGo = () => {};
  const gate = new Promise<{ json: object }>(resolve => (letGo = () => resolve({ json: list('old') })));
  let reads = 0;
  fake.operations['case.list'] = () => (++reads === 2 ? gate : { json: list(reads === 1 ? 'first' : 'new') });
  const streams = fake.streams.length;
  await openTutorial(portal);
  await expect.poll(() => reads).toBe(2);
  await expect.poll(() => fake.streams.length).toBe(streams + 1);
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('listitem')).toHaveText(['C-1001 new']);
  const answered = page.waitForResponse(response => response.url().endsWith('operations/case.list'));
  letGo();
  await (await answered).finished();
  await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 200)));
  await expect(page.getByRole('listitem')).toHaveText(['C-1001 new']);
  expect(portal.problems).toEqual([]);
});

test('files of a record: an older list that comes late does not replace a newer one', async ({ page, portal }) => {
  const { fake } = portal;
  const list = (...names: string[]) => ({ json: { items: names.map(name => ({ id: name, name })) } });
  let letGo = () => {};
  const gate = new Promise<ReturnType<typeof list>>(resolve => (letGo = () => resolve(list('old.txt'))));
  let reads = 0;
  fake.operations['case.files.list'] = () => (++reads === 1 ? gate : list('old.txt', 'added.txt'));
  await portal.open(example('Files of a record'), { address: `/files?id=${ada}` });
  await expect.poll(() => reads).toBe(1);
  await expect.poll(() => fake.streams.length).toBe(1);
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('listitem')).toHaveText(['old.txt', 'added.txt']);
  const answered = page.waitForResponse(response => response.url().endsWith('operations/case.files.list'));
  letGo();
  await (await answered).finished();
  await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 200)));
  await expect(page.getByRole('listitem')).toHaveText(['old.txt', 'added.txt']);
  expect(portal.problems).toEqual([]);
});

test('files of a record: a list that cannot be read does not say that the upload failed', async ({ page, portal }) => {
  const { fake } = portal;
  let uploaded = false;
  fake.operations['case.files.list'] = () => (uploaded ? problem(500, 'failed') : { json: { items: [] } });
  fake.operations['case.files.upload'] = () => ((uploaded = true), { json: {} });
  await portal.open(example('Files of a record'), { address: `/files?id=${ada}` });
  await page.locator('#file').setInputFiles({ name: 'plan.txt', mimeType: 'text/plain', buffer: Buffer.from('plan') });
  const button = page.getByRole('button', { name: 'Upload' });
  await button.click();
  await expect.poll(() => fake.callsTo('operations/case.files.list').length).toBeGreaterThan(1);
  await expect(button).not.toHaveAttribute('aria-disabled');
  await expect(page.getByRole('status')).toHaveText('Uploaded.');
});

test('the tutorial removes previous cases when sign-in ends during a refresh', async ({ page, portal }) => {
  const { fake } = portal;
  const items = [{ id: ada, number: 'C-1001', title: 'Private' }];
  fake.operations['case.list'] = () => ({ json: { items } });
  await openTutorial(portal);
  await expect(page.getByRole('listitem')).toHaveText(['C-1001 Private']);
  await expect.poll(() => fake.callsTo('operations/case.list').length).toBe(2);
  fake.user = null;
  fake.expireTokens();
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('link', { name: 'Sign in' })).toBeVisible();
  await expect(page.locator('#cases')).toBeEmpty();
  expect(portal.problems).toEqual([]);
});

test('the live example clears a refused record and ignores any delayed answer', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.read'] = () => ({ json: { title: 'Private' } });
  await portal.open(example('Live updates'), { address: `/case?id=${ada}` });
  await expect(page.getByRole('heading')).toHaveText('Private');
  let release = () => {};
  fake.operations['case.read'] = () => new Promise(resolve => (release = () => resolve({ json: { title: 'Late' } })));
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect.poll(() => fake.callsTo('operations/case.read').length).toBe(2);
  fake.lastStream.send('ready', { refused: [0] }, '3');
  await expect.poll(() => fake.lastStream.closed).toBe(true);
  const answered = page.waitForResponse(response => response.url().endsWith('operations/case.read'));
  release();
  await (await answered).finished();
  await expect(page.locator('#title')).toBeEmpty();
  await expect(page.getByRole('status')).toContainText('unavailable');
  expect(portal.problems).toEqual([]);
});

test('the save example advises checking the record when the outcome is uncertain', async ({ page, portal }) => {
  portal.fake.operations['case.update'] = () => problem(409, 'outcome_unknown');
  await portal.open(example('Call an operation'), { address: `/form?id=${ada}` });
  await page.getByLabel('Title').fill('Pump');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('status')).toContainText('Check the case');
  expect(portal.problems).toEqual([]);
});

test('the live example clears an error after the next successful refresh', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.read'] = () => problem(500, 'failed');
  await portal.open(example('Live updates'), { address: `/case?id=${ada}` });
  await expect(page.getByRole('status')).toContainText('unavailable');
  fake.operations['case.read'] = () => ({ json: { title: 'Recovered' } });
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.getByRole('heading')).toHaveText('Recovered');
  await expect(page.getByRole('status')).toHaveText('live');
  expect(portal.problems).toEqual([]);
});

test('the file example removes private names when a refresh is denied', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.files.list'] = () => ({ json: { items: [{ id: 'f1', name: 'Private' }] } });
  await portal.open(example('Files of a record'), { address: `/files?id=${ada}` });
  await expect(page.getByRole('listitem')).toHaveText('Private');
  fake.operations['case.files.list'] = () => problem(403, 'denied');
  fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect(page.locator('#files')).toBeEmpty();
  await expect(page.getByText('File list unavailable.')).toBeVisible();
  expect(portal.problems).toEqual([]);
});

test('jobs: a cancellation point hides Stop even while the job is running', async ({ page, portal }) => {
  const { fake } = portal;
  await portal.open(example('Jobs'));
  await page.locator('#rows').setInputFiles({ name: 'rows.csv', mimeType: 'text/csv', buffer: Buffer.from('a,b') });
  await page.getByRole('button', { name: 'Import', exact: true }).click();
  await expect(page.getByRole('status')).toHaveText('Waiting…');
  const stop = page.getByRole('button', { name: 'Stop the import' });
  await expect(stop).toBeVisible();
  fake.updateJob([...fake.jobs.keys()][0]!, { state: 'running', can: { cancel: false }, step: 'Committing' });
  await expect(page.getByRole('status')).toHaveText('Committing');
  await expect(stop).toBeHidden();
  expect(portal.problems).toEqual([]);
});
