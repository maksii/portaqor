// Who is signed in: the token, its renewal, sign-out in another tab and another person at the same browser.
import { calls, choose, compose, expect, openCase, portals, portalSetting, proxyLog, signIn, test } from './pw.mjs';

const TOKEN_LIFETIME = 'ImplicitGrantFlow/TokenExpirationTime';
const tokenRequest = (request) => request.url().includes('/_services/auth/token');

test('the token stays in memory: no storage, address, history or log holds it @every-browser', async ({ open }) => {
  const page = await open(null, '/cases');
  const addresses = [];
  page.on('request', (request) => addresses.push(request.url()));
  const seen = calls(page);
  await signIn(page, 'ada');
  await page.getByLabel('Title contains').fill('Pump');
  await page.getByRole('button', { name: 'Search' }).click();
  const dialog = await openCase(page, 'C-1001');
  await expect(dialog.locator('#files li').first()).toBeVisible();

  const token = seen.find((call) => call.headers.authorization)?.headers.authorization.replace('Bearer ', '');
  expect(token?.split('.')).toHaveLength(3);
  const signature = token.split('.')[2];
  // The client opens no database and no cache of its own.
  expect(await page.evaluate(async () => [(await indexedDB.databases?.())?.length ?? 0, (await caches.keys()).length])).toEqual([0, 0]);
  // Nothing of the portal's session reaches the backend.
  expect(seen.filter((call) => call.headers.cookie)).toEqual([]);

  const stored = await page.evaluate(async () => JSON.stringify([
    { ...localStorage }, { ...sessionStorage }, document.cookie, await indexedDB.databases?.(), await caches.keys(),
    history.state, location.href, document.documentElement.outerHTML, window.name,
  ]));
  const cookies = await page.context().cookies();
  for (const [place, text] of [['storage', stored], ['cookies', JSON.stringify(cookies)], ['addresses', addresses.join('\n')],
    ['the log of the proxy', proxyLog()], ['the logs of the hosts', compose('logs', '--no-log-prefix', 'host-a', 'host-b')]])
    expect(text.includes(signature), `the token is in ${place}`).toBe(false);
});

test('signing out in another tab stops the first one, which then shows nothing', async ({ open }) => {
  test.setTimeout(180_000);
  // With the shortest lifetime a portal gives, the first tab asks for its next token within a minute.
  await portalSetting('customers', TOKEN_LIFETIME, '60');
  try {
    const first = await open('ada');
    await expect(first.locator('#cases tr').filter({ hasText: 'C-1001' })).toBeVisible();
    const dialog = await openCase(first, 'C-1001');
    await expect(dialog.getByRole('link', { name: 'View case notes' })).toBeVisible();
    const second = await open(null, '/status', { context: first.context() });
    await second.getByRole('link', { name: 'Sign out' }).click();
    await expect(second.locator('#visitor')).toContainText('Not signed in');

    await expect(first.getByRole('heading', { name: 'You are signed out' })).toBeVisible({ timeout: 90_000 });
    await expect(first.locator('#cases tr')).toHaveCount(0);
    await expect(first.locator('#case')).toBeHidden();
    await expect(first.locator('#case-notes a[href]')).toHaveCount(0);
    await expect(first.locator('#new')).toBeHidden();
    await expect(first.locator('#visitor')).toHaveText('Not signed in.');
    await expect(first.locator('#sign-in')).toBeFocused();
    expect(await first.content()).not.toContain('Leaking valve');
  } finally {
    await portalSetting('customers', TOKEN_LIFETIME, null);
  }
});

test('when somebody else signs in, the first tab reloads and shows nothing of the one before @every-browser', async ({ open }) => {
  const first = await open('ada');
  const dialog = await openCase(first, 'C-1001');
  await expect(dialog.getByRole('button', { name: 'private-ada.txt', exact: true })).toBeVisible();

  const second = await open(null, '/status', { context: first.context() });
  await second.getByRole('link', { name: 'Sign out' }).click();
  await signIn(second, 'bram');

  await expect(first.locator('#visitor')).toContainText('Signed in as Bram', { timeout: 30_000 });
  await expect(first.getByRole('dialog')).toBeHidden();
  await expect(first.locator('#cases tr').filter({ hasText: 'C-1003' })).toBeVisible();
  expect(await first.content()).not.toContain('private-ada.txt');
});

test('a page that is used for minutes gets a new token before the old one ends', async ({ open }) => {
  test.setTimeout(420_000);
  await portalSetting('customers', TOKEN_LIFETIME, '60');
  try {
    const page = await open('ada');
    let tokens = 0;
    const refused = [];
    page.on('request', (request) => { if (tokenRequest(request)) tokens++; });
    page.on('response', (response) => { if (response.status() === 401) refused.push(response.url()); });
    const end = Date.now() + 300_000;
    while (Date.now() < end) {
      const answered = page.waitForResponse((response) => response.url().endsWith('/operations/case.list'));
      await page.getByRole('button', { name: 'Search' }).click();
      expect((await answered).status()).toBe(200);
      await page.waitForTimeout(10_000);
    }
    expect(refused).toEqual([]);
    expect(tokens).toBeGreaterThanOrEqual(5);
  } finally {
    await portalSetting('customers', TOKEN_LIFETIME, null);
  }
});
