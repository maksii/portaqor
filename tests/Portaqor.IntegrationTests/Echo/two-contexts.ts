// Pages of one portal in a real browser, each in a context of its own and with an address of Portaqor of its own. The browser runs in
// Playwright's image and reaches this machine's loopback addresses through the connection. Settings: { browser, portal, clientId, site, pages:
// [{ api, cookie }] }. The test writes [number, "eval", page, expression] in a line and gets ["done", number, result] or ["failed", number, text].
import { readFile } from 'node:fs/promises';
import { stripTypeScriptTypes } from 'node:module';
import { createInterface } from 'node:readline';

const { chromium } = await import('../../../src/client/node_modules/playwright-core/index.mjs');
const settings = JSON.parse(process.argv[2]!);
const print = (...line: unknown[]) => console.log(JSON.stringify(line));

// The browser client as it is in src/client, without a build. The page shows the temporary state of the room and keeps the numbered messages.
const client = new URL('../../../src/client/src/', import.meta.url);
const html = (api: string) => `<!doctype html><meta charset="utf-8"><title>Room</title><ul id="who"></ul>
<script type="module">
  import { createClient } from '/client/index.ts';
  import { times } from '/client/time.ts';
  // A stream that does not start within 5 seconds is taken as held back by a proxy, and the page asks for changes instead for 5 minutes. A busy
  // test machine is that slow now and then, and this test is about streams.
  times.ready = 20_000;
  const portaqor = createClient(${JSON.stringify({ url: api, site: settings.site, clientId: settings.clientId })});
  const room = 'r1';
  const seen = { numbers: [], ready: 0, resets: 0 };
  let reading = Promise.resolve();
  const show = () => {
    reading = reading.then(async () => {
      const lists = await Promise.all(['presence', 'brief'].map(name => portaqor.run('state.get', { room, name })));
      document.querySelector('#who').replaceChildren(...lists.flatMap(list => list.items).map(entry =>
        Object.assign(document.createElement('li'), { textContent: entry.name + ' ' + entry.status })));
    }).catch(() => undefined);
  };
  portaqor.follow({ scopes: [{ name: 'room', key: room }] }, {
    onReady: () => (seen.ready++, show()),
    onReset: () => (seen.resets++, show()),
    onState: show,
    onMessage: ({ data }) => seen.numbers.push(data.number),
  });
  Object.assign(window, { portaqor, seen });
</script>`;

const browser = await chromium.connect(settings.browser, { exposeNetwork: '<loopback>' });
const pages = [];
for (const { api, cookie } of settings.pages) {
  const context = await browser.newContext();
  const [name, value] = cookie.split('=');
  await context.addCookies([{ name, value, url: settings.portal }]);
  // The page is one of the portal, so its origin is the one that Portaqor allows. The token address is answered by the portal itself.
  await context.route(`${settings.portal}/room`, route => route.fulfill({ contentType: 'text/html; charset=utf-8', body: html(api) }));
  await context.route(`${settings.portal}/client/*`, async route => {
    const file = new URL(route.request().url()).pathname.slice('/client/'.length);
    await route.fulfill({ contentType: 'text/javascript', body: stripTypeScriptTypes(await readFile(new URL(file, client), 'utf8')) });
  });
  const page = await context.newPage();
  page.on('pageerror', error => print('error', String(error)));
  await page.goto(`${settings.portal}/room`);
  pages.push(page);
}
print('open');

createInterface({ input: process.stdin })
  .on('line', line => {
    const [number, , page, expression] = JSON.parse(line) as [number, string, number, string];
    pages[page]!.evaluate(expression).then(
      result => print('done', number, result ?? null),
      (error: unknown) => print('failed', number, String(error)),
    );
  })
  .on('close', () => void browser.close().finally(() => process.exit(0)));
