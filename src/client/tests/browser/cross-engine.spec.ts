import type { Client } from '../../src/index.ts';
import { ada } from '../fake-server.ts';
import { clientPage, expect, readLog, test } from './portal.ts';

declare const portaqor: Client;
declare const log: string[];

test('Chromium and Firefox receive the same messages under independent sign-ins', async ({
  playwright, page, portal,
}) => {
  const { fake } = portal;
  const sessions = new Set<string>();
  fake.user = call => {
    const cookie = call.headers['cookie'];
    if (cookie !== 'session=one' && cookie !== 'session=two') return null;
    sessions.add(cookie);
    return ada;
  };
  const firefox = await playwright.firefox.launch();
  try {
    const profile = await firefox.newContext();
    const other = await profile.newPage();
    profile.on('weberror', error => portal.problems.push(String(error.error())));
    const tabs = [page, other];
    await Promise.all(tabs.map(async (tab, index) => {
      await tab.context().addCookies([{ name: 'session', value: index ? 'two' : 'one', url: fake.portalUrl }]);
      await portal.open(clientPage(), { page: tab });
      await tab.evaluate(() => {
        portaqor.follow({ messages: true }, {
          onReady: () => log.push('ready'),
          onMessage: message => log.push(String(message.data)),
        });
      });
      await expect.poll(() => readLog(tab)).toEqual(['ready']);
    }));
    expect(sessions.size).toBe(2);
    expect(fake.tokenRequests).toHaveLength(2);
    expect(fake.streams).toHaveLength(2);
    for (const stream of fake.streams) stream.send('message', { type: 'notice', data: 'first' }, '2');
    for (const tab of tabs) await expect.poll(() => readLog(tab)).toEqual(['ready', 'first']);

    await page.evaluate(() => portaqor.endSession());
    const active = () => fake.streams.filter(stream => !stream.closed);
    await expect.poll(() => active().length).toBe(1);
    active()[0]!.send('message', { type: 'notice', data: 'second' }, '3');
    await expect.poll(() => readLog(other)).toEqual(['ready', 'first', 'second']);
    expect(await readLog(page)).toEqual(['ready', 'first', 'signedout']);
    expect(fake.tokenRequests).toHaveLength(2);
    await profile.close();
    await expect.poll(() => active().length).toBe(0);
    expect(portal.problems).toEqual([]);
  } finally {
    await firefox.close();
  }
});
