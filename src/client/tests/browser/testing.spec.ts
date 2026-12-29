import { test as base } from '@playwright/test';
import type { Client } from '../../src/index.ts';
import { ada, fakePortaqor, once } from '../../testing/index.ts';
import { clientPage, expect, readLog, test } from './portal.ts';

declare const portaqor: Client;
declare const follow: (topics: object) => void;

// The page keeps its real addresses here. Nothing leaves the browser.
test('a page with its real addresses runs against routes, with calls, files, jobs and live updates', async ({ page, portal }) => {
  const fake = await fakePortaqor();
  try {
    fake.operations['order.read'] = call => ({ json: { title: call.json.id } });
    fake.operations['order.upload'] = once(call => ({ json: call.parts }));
    await page.route('https://portal.example.com/**', async route => {
      const url = new URL(route.request().url());
      if (url.pathname === '/_services/auth/token') return route.fallback();
      const file = portal.fake.pages[url.pathname];
      return route.fulfill(file
        ? { contentType: 'text/javascript', body: file.text ?? '' }
        : { contentType: 'text/html', body: `<!doctype html><title>Portal</title>${clientPage()}` });
    });
    await page.route(url => url.hostname === 'api.example.com' || url.pathname === '/_services/auth/token', fake.route);
    await page.goto('https://portal.example.com/orders');
    expect(await page.evaluate(() => portaqor.run('order.read', { id: 'A' }))).toEqual({ title: 'A' });
    expect(await page.evaluate(() => portaqor.run('order.upload', { id: 'A' }, { file: new File(['x'], 'a.txt') }))).toEqual(['input', 'file']);
    await page.evaluate(key => follow({ scopes: [{ name: 'order', key }] }), ada);
    await expect.poll(() => readLog(page)).toContain('ready');
    fake.publish('changed', { scope: 'order', key: ada });
    await expect.poll(() => readLog(page), { timeout: 20_000 }).toContain(`changed ${ada}`);
    const result = page.evaluate(async () => (await (await portaqor.startJob('order.export')).finished()).result);
    await expect.poll(() => fake.jobs.size).toBe(1);
    fake.updateJob([...fake.jobs.keys()][0]!, { state: 'succeeded', result: { rows: 3 } });
    expect(await result).toEqual({ rows: 3 });
    expect(portal.fake.calls).toEqual([]);
    expect(portal.problems).toEqual([]);
  } finally {
    await fake.stop();
  }
});

base('the published types accept a route of Playwright', async ({ page }) => {
  const fake = await fakePortaqor();
  await page.route('**/v1/**', fake.route);
  await fake.stop();
});
