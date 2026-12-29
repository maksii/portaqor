import { expect, test, version } from './portal.ts';

const classic = `<script src="/portaqor-client-${version}.classic.js"></script>`;
const esm = `/portaqor-client-${version}.js`;

test('importing before a component mounts leaves the page idle and its globals free', async ({ portal, page }) => {
  await portal.open(`
    <script>
      function unexpected() { throw Error('Unexpected work during import'); }
      window.addEventListener = document.addEventListener = unexpected;
      window.fetch = window.BroadcastChannel = window.setTimeout = window.setInterval = unexpected;
    </script>
    <script type="module">
      import * as first from '${esm}';
      import * as second from '${esm}';
      if (first === second && !('Portaqor' in window)) document.title = first.version;
    </script>`);
  expect(portal.problems).toEqual([]);
  expect(await page.title()).toBe(version);
});

test('a repeated classic script keeps the first API and its error type', async ({ portal, page }) => {
  await portal.open(`
    <script>const before = Object.getOwnPropertyNames(window);</script>
    ${classic}
    <script>
      const original = Portaqor;
      const problem = new Portaqor.PortaqorError('denied');
    </script>
    ${classic}
    <script>
      document.title = JSON.stringify([
        Portaqor.version, original === Portaqor, problem instanceof Portaqor.PortaqorError,
        Object.getOwnPropertyNames(window).filter(key => !before.includes(key)),
      ]);
    </script>`);
  expect(portal.problems).toEqual([]);
  expect(JSON.parse(await page.title())).toEqual([version, true, true, ['Portaqor']]);
});

test('the classic script leaves an earlier version in place and the module works alongside it', async ({ portal, page }) => {
  await portal.open(`
    <script>window.Portaqor = { version: 'old' };</script>
    ${classic}
    <script type="module">
      import * as portalClient from '${esm}';
      document.title = Portaqor.version + '/' + portalClient.version;
    </script>`);
  expect(portal.problems).toEqual([]);
  expect(await page.title()).toBe('old/' + version);
});

test('loading either format respects page-owned bindings and named elements', async ({ portal, page }) => {
  for (const [owner, unchanged] of [
    [`<script>Object.defineProperty(window, 'Portaqor', { get() { throw Error('read'); }, set() { throw Error('write'); } });</script>`,
      "typeof Object.getOwnPropertyDescriptor(window, 'Portaqor').get === 'function'"],
    [`<script>const Portaqor = 'page';</script>`, "Portaqor === 'page' && !('Portaqor' in window)"],
    [`<form id="Portaqor"></form>`, "window.Portaqor === document.querySelector('form')"],
  ] as const) {
    await portal.open(`
      ${owner}
      ${classic}
      <script type="module">
        import { version } from '${esm}';
        if (${unchanged}) document.title = version;
      </script>`);
    expect(portal.problems).toEqual([]);
    expect(await page.title()).toBe(version);
  }
});

test('both core clients work under the portal policy without loading the full client', async ({ portal, page }) => {
  portal.fake.operations['read'] = () => ({ json: true });
  const script = `<script src="/portaqor-client-${version}.core.classic.js"></script>`;
  await portal.open(`
    ${script}
    <script>const first = PortaqorCore;</script>
    ${script}
    <script type="module">
      import * as core from '/portaqor-client-${version}.core.js';
      const options = { url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' };
      const answers = [first === PortaqorCore, 'Portaqor' in window];
      for (const api of [core, PortaqorCore]) {
        const client = api.createClient(options);
        answers.push(await client.run('read'), 'mount' in client);
        client.close();
      }
      document.title = JSON.stringify(answers);
    </script>`);
  await expect(page).toHaveTitle('[true,false,true,false,true,false]');
  expect(portal.problems).toEqual([]);
  expect(portal.addresses.filter(url => url.includes('portaqor-client-')).every(url => url.includes('.core.'))).toBe(true);
});
