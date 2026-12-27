import type { Page } from '@playwright/test';
import type { Client } from '../../src/index.ts';
import { Inbox } from './inbox.ts';
import { clientPage, expect, readLog, test, version } from './portal.ts';

declare const alerts: typeof import('../../src/browser.ts');
declare const portaqor: Client;
declare const log: string[];
declare const notices: { title: string; options: NotificationOptions; banner?: EventTarget & { closed: boolean } }[];
declare const binding: ReturnType<typeof alerts.followNotifications>;

const modulePath = `/portaqor-client-${version}.browser.js`;
const classicPath = `/portaqor-client-${version}.browser.classic.js`;
const classic = `<script src="${classicPath}"></script>`;
const modulePage = clientPage() + `
  <script type="module">
    import * as alerts from '${modulePath}';
    window.alerts = alerts;
  </script>`;

test('loading either browser helper leaves the host and its permissions alone', async ({ portal, page }) => {
  await portal.open(`
    <script>
      function unexpected() { throw Error('Unexpected work during import'); }
      window.addEventListener = document.addEventListener = window.fetch = window.setTimeout = unexpected;
      Object.defineProperty(window, 'Notification', { get: unexpected });
      Object.defineProperty(navigator, 'serviceWorker', { get: unexpected });
      const before = Object.getOwnPropertyNames(window);
    </script>
    ${classic}
    <script>const first = PortaqorBrowser;</script>
    ${classic}
    <script type="module">
      import { followNotifications } from '${modulePath}';
      if (first === PortaqorBrowser && typeof followNotifications === 'function')
        document.title = Object.getOwnPropertyNames(window).filter(key => !before.includes(key)).join(',');
    </script>`);
  expect(await page.title()).toBe('PortaqorBrowser');
  expect(portal.problems).toEqual([]);
});

test('a page-owned PortaqorBrowser survives the classic script and the module works alongside it', async ({ portal, page }) => {
  for (const [owner, unchanged] of [
    [`<script>window.PortaqorBrowser = { version: 'old' };</script>`, "PortaqorBrowser.version === 'old'"],
    [`<script>Object.defineProperty(window, 'PortaqorBrowser', { get() { throw Error('read'); }, set() { throw Error('write'); } });</script>`,
      "typeof Object.getOwnPropertyDescriptor(window, 'PortaqorBrowser').get === 'function'"],
    [`<script>const PortaqorBrowser = 'page';</script>`, "PortaqorBrowser === 'page' && !('PortaqorBrowser' in window)"],
    [`<form id="PortaqorBrowser"></form>`, "window.PortaqorBrowser === document.querySelector('form')"],
  ] as const) {
    await portal.open(`
      ${owner}
      ${classic}
      <script type="module">
        import { browserCapabilities } from '${modulePath}';
        if (${unchanged}) document.title = typeof browserCapabilities().notifications;
      </script>`);
    expect(await page.title()).toBe('string');
    expect(portal.problems).toEqual([]);
  }
});

// Keep native prompts and OS alerts out of the runner while exercising the published client on a real stream.
async function mockNotifications(page: Page, permission: NotificationPermission | 'unsupported', result: 'show' | 'error' = 'show') {
  await page.addInitScript(({ permission, result }) => {
    Object.assign(window, { notices: [] });
    class Banner extends EventTarget {
      static permission = permission;
      closed = false;
      static async requestPermission() {
        log.push('prompt ' + navigator.userActivation.isActive);
        return Banner.permission = 'granted';
      }
      constructor(title: string, options: NotificationOptions) {
        super();
        notices.push({ title, options, banner: this });
        queueMicrotask(() => this.dispatchEvent(new Event(result)));
      }
      close() {
        this.closed = true;
        this.dispatchEvent(new Event('close'));
      }
    }
    Object.defineProperty(window, 'Notification', { value: permission === 'unsupported' ? undefined : Banner });
  }, { permission, result });
}

test('classic scripts present in the page until the user opts in and dispose the desktop banner', async ({ portal, page }) => {
  const inbox = new Inbox(portal.fake);
  const first = inbox.add('before');
  await mockNotifications(page, 'default');
  await portal.open(`
    <button>Enable notifications</button>
    <script src="/portaqor-client-${version}.classic.js"></script>
    ${classic}
    <script>
      window.log = [];
      PortaqorBrowser.requestNotificationPermission().then(value => log.push(value));
      const client = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
      window.binding = PortaqorBrowser.followNotifications(client, { notifications: ['review'] }, {
        describe: () => ({ title: 'Review', body: 'Open the portal' }),
        fallback: message => log.push('page ' + message.data),
        onClick: message => log.push('click ' + message.data),
      });
      document.querySelector('button').addEventListener('click', async () => {
        log.push(await PortaqorBrowser.requestNotificationPermission());
      });
    </script>`);
  await expect.poll(() => inbox.acknowledged).toEqual([first]);
  expect(await readLog(page)).toEqual(['default', 'page before']);
  await page.getByRole('button').click();
  await expect.poll(() => readLog(page)).toEqual(['default', 'page before', 'prompt true', 'granted']);
  const next = inbox.add('after');
  inbox.hint();
  await expect.poll(() => inbox.acknowledged).toEqual([first, next]);
  expect(await page.evaluate(() => notices.map(({ title, options }) => ({ title, options })))).toEqual([
    { title: 'Review', options: { body: 'Open the portal', tag: 'portaqor:' + next } },
  ]);
  await page.evaluate(() => notices[0]!.banner!.dispatchEvent(new Event('click')));
  await expect.poll(() => readLog(page)).toContain('click after');
  expect(await page.evaluate(() => notices[0]!.banner!.closed)).toBe(true);
  await page.evaluate(() => binding.close());
  await expect.poll(() => portal.fake.lastStream.closed).toBe(true);
  expect(portal.problems).toEqual([]);
});

test('an interrupted fallback releases the notification to another tab', async ({ page, context, portal }) => {
  const inbox = new Inbox(portal.fake);
  const id = inbox.add('pending');
  await mockNotifications(page, 'denied');
  await portal.open(modulePage);
  expect(await page.evaluate(() => 'PortaqorBrowser' in window)).toBe(false);
  await page.evaluate(() => {
    const stop = new AbortController();
    alerts.followNotifications(portaqor, { notifications: ['review'] }, {
      signal: stop.signal,
      describe: () => ({ title: 'Review' }),
      async fallback(message, notice) {
        log.push(notice.title + ' ' + message.data);
        await new Promise(() => {});
      },
    });
    addEventListener('unmount', () => stop.abort(), { once: true });
  });
  await expect.poll(() => readLog(page)).toEqual(['Review pending']);
  expect(inbox.acknowledged).toEqual([]);
  await page.evaluate(() => dispatchEvent(new Event('unmount')));
  await expect.poll(() => inbox.released).toEqual([id]);
  const next = await context.newPage();
  await mockNotifications(next, 'unsupported');
  await portal.open(modulePage, { page: next });
  await next.evaluate(() => {
    log.push(alerts.browserCapabilities().notifications);
    alerts.followNotifications(portaqor, { notifications: ['review'] }, {
      describe: () => ({ title: 'Review' }),
      fallback(message) { log.push(String(message.deliveryId)); },
    });
  });
  await expect.poll(() => inbox.acknowledged).toEqual([id]);
  expect(await readLog(next)).toEqual(['unsupported', id]);
  expect(portal.problems).toEqual([]);
});

test('sign-out dismisses the banner used after a worker failure and ignores a late click', async ({ page, portal }) => {
  const inbox = new Inbox(portal.fake);
  const id = inbox.add('review');
  await mockNotifications(page, 'granted');
  await portal.open(modulePage);
  await page.evaluate(() => {
    Object.assign(navigator.serviceWorker, {
      async getRegistration() {
        return {
          active: {},
          async showNotification() {
            log.push('worker');
            throw new Error('Unavailable');
          },
        };
      },
    });
    alerts.followNotifications(portaqor, { notifications: ['review'] }, {
      describe: () => ({ title: 'Review' }),
      fallback() { log.push('page'); },
      onClick() { log.push('late click'); },
      onEnd(error) { log.push(error.code); },
    });
  });
  await expect.poll(() => inbox.acknowledged).toEqual([id]);
  expect(await page.evaluate(() => {
    portaqor.endSession();
    const banner = notices[0]!.banner!;
    banner.dispatchEvent(new Event('click'));
    return banner.closed;
  })).toBe(true);
  expect(await readLog(page)).toEqual(['worker', 'sign_in', 'signedout']);
  expect(portal.problems).toEqual([]);
});

test('a notification and a widget share the stream across reconnects and filter replay independently', async ({
  page, context, portal,
}) => {
  const inbox = new Inbox(portal.fake);
  await mockNotifications(page, 'granted', 'error');
  await portal.open(modulePage);
  await page.evaluate(() => {
    const topics = { notifications: ['review'] };
    alerts.followNotifications(portaqor, topics, {
      describe: () => ({ title: 'Review' }),
      messageKey: message => String(message.data),
      fallback(message) { log.push('page ' + message.data); },
    });
    portaqor.mount(topics, { onMessage(message) { log.push('widget ' + message.data); } });
  });
  await expect.poll(() => inbox.claims).toBe(1);
  expect(portal.fake.streams).toHaveLength(1);
  for (const id of ['2', '3']) portal.fake.lastStream.send('message', { type: 'review', data: 'news' }, id);
  await expect.poll(async () => (await readLog(page)).sort()).toEqual(['page news', 'widget news', 'widget news']);
  await context.setOffline(true);
  await expect.poll(() => page.evaluate(() => navigator.onLine)).toBe(false);
  const missed = inbox.add('offline');
  await context.setOffline(false);
  await expect.poll(() => inbox.acknowledged).toEqual([missed]);
  expect((await readLog(page)).sort()).toEqual(['page news', 'page offline', 'widget news', 'widget news', 'widget offline']);
  expect(await page.evaluate(() => notices.length)).toBe(2);
  expect(portal.problems).toEqual([]);
});

test('the portal worker routes a click to the owner without carrying the message or its lease', async ({
  page, context, portal,
}) => {
  // The worker is the portal's. Only native display and the OS click are simulated.
  portal.fake.pages['/worker.js'] = {
    headers: { 'Content-Type': 'text/javascript' },
    text: `
      importScripts('${classicPath}');
      PortaqorBrowser.installNotificationClicks();
      addEventListener('message', event => {
        const click = Object.assign(new Event('notificationclick'), {
          notification: { ...event.data, close() {} },
          waitUntil: promise => event.waitUntil(promise),
        });
        dispatchEvent(click);
      });`,
  };
  const inbox = new Inbox(portal.fake);
  const id = inbox.add('private details');
  await mockNotifications(page, 'granted');
  await portal.open(modulePage);
  const capabilities = await page.evaluate(async () => {
    await navigator.serviceWorker.register('/worker.js');
    await navigator.serviceWorker.ready;
    ServiceWorkerRegistration.prototype.showNotification = async function (title, options = {}) {
      notices.push({ title, options });
    };
    Object.assign(navigator, {
      async setAppBadge() { log.push('badge'); },
      async clearAppBadge() { log.push('clear'); },
    });
    alerts.followNotifications(portaqor, { notifications: ['review'] }, {
      describe: () => ({ title: 'Review', silent: true }),
      fallback() { log.push('page'); },
      onClick(message) { log.push(String(message.data)); },
      badge: true,
    });
    return alerts.browserCapabilities();
  });
  expect(capabilities).toMatchObject({ notifications: 'granted', serviceWorker: true, badge: true });
  await expect.poll(() => inbox.acknowledged).toEqual([id]);
  const displayed = await page.evaluate(() => notices);
  expect(displayed).toEqual([{
    title: 'Review', options: { tag: 'portaqor:' + id, silent: true, data: { portaqorClick: expect.any(String) } },
  }]);
  const leases = portal.fake.callsTo('notifications').flatMap(call => call.json.acknowledge ?? []);
  expect(leases).toHaveLength(1);
  const clickId = displayed[0]!.options.data.portaqorClick;
  expect([id, 'private details', ...leases]).not.toContain(clickId);
  expect(await readLog(page)).toEqual(['badge']);
  const other = await context.newPage();
  await mockNotifications(other, 'granted');
  await portal.open(modulePage, { page: other });
  await other.evaluate(() => {
    alerts.followNotifications(portaqor, { notifications: ['review'] }, {
      describe: () => ({ title: 'Review' }),
      fallback() { log.push('other page'); },
      onClick() { log.push('other clicked'); },
    });
  });
  await page.evaluate(async () => {
    const worker = await navigator.serviceWorker.ready;
    worker.active!.postMessage(notices[0]!.options);
  });
  await expect.poll(async () => (await readLog(page)).sort()).toEqual(['badge', 'clear', 'private details']);
  expect(await readLog(other)).toEqual([]);
  expect(portal.problems).toEqual([]);
});
