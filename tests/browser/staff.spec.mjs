// Staff work on the real system: from the reference that a visitor reads out to the call, and a waiting import that they stop.
import { backend, expect, orderNumberFile, scan, startImport, test } from './pw.mjs';

async function staff(open, user) {
  const page = await open(null, '/status', { ignoreHTTPSErrors: true });
  await page.goto(`${backend}/admin`);
  await page.getByRole('radio', { name: new RegExp(`^${user} `) }).check();
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.waitForURL((url) => url.href.startsWith(backend));
  return page;
}

test('staff find a denied request by its reference, and stop a waiting import that its page then shows', async ({ open }) => {
  const ada = await open('ada', '/orders');
  // The page lists an account that this visitor may see and may not import into.
  await ada.getByLabel('Account').selectOption({ label: 'Fernhollow North Depot' });
  await ada.getByLabel('File', { exact: true }).setInputFiles(orderNumberFile());
  await ada.getByRole('button', { name: 'Start the import' }).click();
  await expect(ada.locator('#import-message')).toHaveText('This item is unavailable or you do not have permission to continue.');

  const waiting = await startImport(ada, 'orders.csv', orderNumberFile().buffer);
  await expect(waiting.locator('.state')).toHaveText('Waiting for approval');
  const job = await waiting.getAttribute('data-job');

  // A wrong kind of file names the request, so that the visitor can read its reference to staff.
  await ada.getByLabel('File', { exact: true }).setInputFiles({ name: 'orders.xlsx', mimeType: 'application/octet-stream', buffer: Buffer.from('not a workbook') });
  await ada.getByRole('button', { name: 'Start the import' }).click();
  await expect(ada.locator('#import-message')).toContainText('Reference: ');
  const reference = (await ada.locator('#import-message').textContent()).match(/Reference: (\S+)/)[1];

  const admin = await staff(open, 'Sana');
  await admin.goto(`${backend}/admin/reference`);
  await admin.getByRole('textbox', { name: 'Reference number' }).fill(reference.toLowerCase());
  await admin.keyboard.press('Enter');
  await expect(admin.getByRole('heading', { level: 1, name: `Reference ${reference}` })).toBeVisible();
  // What the service writes about its calls arrives a moment after the answer, so staff may have to look twice.
  await expect(async () => {
    await admin.reload();
    await expect(admin.getByRole('table', { name: 'Denied and failed requests' })).toContainText('orders.import', { timeout: 1000 });
  }).toPass({ timeout: 30_000 });
  expect(await scan(admin)).toEqual([]);

  await admin.goto(`${backend}/admin/jobs/${job}`);
  // The region for messages is there, empty, before the first one, or a screen reader would not announce it.
  await expect(admin.getByRole('status')).toHaveCount(1);
  await expect(admin.locator('#result')).toHaveCSS('display', 'block');
  await admin.getByRole('button', { name: 'Cancel job' }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click();
  await expect(admin.getByRole('status').filter({ hasText: 'The job is cancelled.' })).toBeVisible();
  await expect(waiting.locator('.state')).toHaveText('Stopped', { timeout: 30_000 });
});

test('staff checklist resubmission requires a secure sign-in @every-browser', async ({ open, browserName }) => {
  const customer = await open('ada', '/cases');
  const caseId = await customer.locator('#cases button[data-key]').first().getAttribute('data-key');
  const source = await customer.evaluate(async caseId => {
    const { portaqor } = await import('/sample.js');
    const job = await portaqor.startJob('case.checklist', { caseId, checks: 2, seconds: 1 });
    return { id: job.id, state: (await job.finished()).state };
  }, caseId);
  expect(source.state).toBe('succeeded');

  const admin = await staff(open, 'Sana');
  // WebKit won't send secure correlation cookies over loopback HTTP. StaffBrowserTests runs this path over HTTPS.
  if (browserName === 'webkit' && backend.startsWith('http:')) {
    await expect(admin.getByRole('heading', { level: 1 })).toHaveText('Sign-in failed');
    await expect(admin.getByRole('button', { name: 'Sign out' })).toHaveCount(0);
    return;
  }
  await admin.goto(`${backend}/admin/jobs`);
  await admin.getByLabel('Job ID').fill(source.id);
  await admin.getByRole('button', { name: 'Show' }).click();
  await admin.getByRole('link', { name: 'case.checklist' }).click();
  await expect(admin.getByRole('button', { name: 'Retry failed job' })).toHaveCount(0);
  await admin.getByRole('button', { name: 'Resubmit as new job' }).click();
  await admin.getByRole('dialog', { name: /duplicate changes/ }).getByRole('button', { name: 'Confirm' }).click();
  await expect(admin.getByRole('status')).toContainText('A new job was queued');
  const child = new URL(admin.url()).pathname.split('/').at(-1);
  expect(child).not.toBe(source.id);
  await expect(admin.getByRole('link', { name: source.id })).toBeVisible();
  const outcome = await customer.evaluate(async id => {
    const { portaqor } = await import('/sample.js');
    return portaqor.job(id).finished();
  }, child);
  expect(outcome).toMatchObject({ state: 'succeeded', result: { checks: 2 } });
  await admin.getByRole('link', { name: 'Refresh' }).click();
  await expect(admin.getByRole('table', { name: /Finished steps/ }).getByRole('rowheader')).toHaveText(['check-1', 'check-2']);
  await admin.getByRole('link', { name: 'Job audit' }).click();
  const entry = admin.getByRole('row').filter({ hasText: 'staff job.resubmit' });
  await expect(entry).toContainText(source.id);
  await expect(entry).toContainText('Succeeded');
});

test('staff who only read change nothing, and somebody without a role sees nothing', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const waiting = await startImport(ada, 'orders.csv', orderNumberFile().buffer);
  const job = await waiting.getAttribute('data-job');

  const viewer = await staff(open, 'Viktor');
  await viewer.goto(`${backend}/admin/jobs/${job}`);
  await expect(viewer.getByRole('heading', { level: 1 })).toContainText('orders.import');
  await expect(viewer.getByRole('button', { name: 'Cancel job' })).toHaveCount(0);

  const neither = await staff(open, 'Nora');
  await expect(neither.getByRole('heading', { level: 1 })).toHaveText('No access');
  // Without a session, a page of a job leads back to the sign-in and shows nothing of the job.
  await neither.goto(`${backend}/admin/jobs/${job}`);
  await expect(neither.getByRole('radio').first()).toBeVisible();
  expect(await neither.content()).not.toContain('orders.import');
  await waiting.getByRole('button', { name: 'Stop' }).click();
  await expect(waiting.locator('.state')).toHaveText('Stopped');
});
