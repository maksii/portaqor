// The content security policy of the site and the permission of the browser to call another address.
import { backend, expect, openCase, proxyLog, signIn, test } from './pw.mjs';
import { unique } from './data.mjs';

const preflights = (site, operation) =>
  proxyLog().split('\n').filter((line) => line.includes(`"OPTIONS /v1/${site}/operations/${operation} `)).length;

for (const [portal, policy, part] of [
  ['customers', 'the default policy of new sites', 'content.powerapps.com'],
  ['partners', 'a policy of its own with connect-src', `connect-src 'self' ${backend}`],
]) {
  test(`the pages work under ${policy}, and the browser asks for permission once @every-browser`, async ({ open, browserName }) => {
    const before = preflights(portal, 'case.list');
    const page = await open(null, '/cases', { portal });
    const answer = await page.request.get(page.url());
    expect(answer.headers()['content-security-policy']).toContain(part);
    await signIn(page, 'ada', '/cases', portal);
    await expect(page.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
    for (const search of ['Pump', '']) {
      const answered = page.waitForResponse((response) => response.url().endsWith('/operations/case.list'));
      await page.getByLabel('Title contains').fill(search);
      await page.getByRole('button', { name: 'Search' }).click();
      await answered;
    }
    // Chromium shows each preflight to the proxy. It keeps the permission for two hours, the others decide for themselves.
    if (browserName === 'chromium') expect(preflights(portal, 'case.list') - before).toBe(1);

    const dialog = await openCase(page, 'C-1001');
    const comment = `Under ${portal} ${unique()}`;
    await dialog.getByLabel('Comment', { exact: true }).fill(comment);
    await dialog.getByRole('button', { name: 'Send' }).click();
    await expect(dialog.locator('#comments li').filter({ hasText: comment })).toBeVisible();
    const name = `policy-${unique()}.txt`;
    await dialog.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'text/plain', buffer: Buffer.from(portal) });
    await dialog.getByRole('button', { name: 'Upload' }).click();
    const download = page.waitForEvent('download');
    await dialog.getByRole('button', { name, exact: true }).click();
    expect((await download).suggestedFilename()).toBe(name);
  });
}
