import { test as base, expect, type Page } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import { fakePortaqor, type FakePortaqor } from '../../testing/index.ts';

const { version } = JSON.parse(await readFile(new URL('../../package.json', import.meta.url), 'utf8'));
const files = ['', '.classic', '.core', '.core.classic', '.browser', '.browser.classic'].map(suffix => `portaqor-client-${version}${suffix}.js`);

/** Microsoft's default for sites created since November 2025, with the nonce of this page. */
const policy =
  "script-src 'self' content.powerapps.com content.powerapps.us content.appsplatform.us content.powerapps.cn 'nonce-abc'; style-src 'unsafe-inline' https:;";

export interface Portal {
  fake: FakePortaqor;
  /** Violations of the content security policy and errors of page scripts. */
  problems: string[];
  /** Every address that a page asked for. */
  addresses: string[];
  /** Serves the HTML as a page of the portal and opens it. */
  open(html: string, options?: { page?: Page; address?: string; policy?: string }): Promise<void>;
}

/** Runs the client in a page. `portaqor` is the client and `log` a list for the test. */
export const clientPage = (options = `clientId: 'portaqor'`) => `
  <main></main>
  <script type="module">
    import * as Portaqor from '/portaqor-client-${version}.js';
    const portaqor = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', ${options} });
    const log = [];
    for (const name of ['signedout', 'otheruser', 'idle', 'active']) portaqor.addEventListener(name, () => log.push(name));
    const follow = topics => portaqor.follow(topics, {
      onReady: () => log.push('ready'), onReset: () => log.push('reset'), onMode: mode => log.push(mode),
      onChanged: ({ key }) => log.push('changed ' + key), onJob: job => log.push('job ' + job.state),
      onEnd: error => log.push('end ' + error.code),
    });
    Object.assign(window, { Portaqor, portaqor, log, follow });
  </script>`;

export const test = base.extend<{ portal: Portal }>({
  portal: async ({ context, page }, use) => {
    const fake = await fakePortaqor();
    const problems: string[] = [];
    const addresses: string[] = [];
    context.on('request', request => addresses.push(request.url()));
    context.on('weberror', error => problems.push(String(error.error())));
    context.on('console', message => {
      if (/content.security.policy/i.test(message.text())) {
        problems.push(message.text());
      }
    });
    for (const file of files) {
      fake.pages[`/${file}`] = {
        headers: { 'Content-Type': 'text/javascript' },
        text: await readFile(new URL(`../../dist/${file}`, import.meta.url), 'utf8'),
      };
    }
    await use({
      fake,
      problems,
      addresses,
      async open(html, options = {}) {
        const address = options.address ?? '/page';
        fake.pages[address.split('?')[0] ?? address] = {
          headers: { 'Content-Type': 'text/html; charset=utf-8', 'Content-Security-Policy': options.policy ?? policy },
          text: `<!doctype html><title>Portal</title>${html
            .replaceAll('<script', '<script nonce="abc"')
            .replaceAll('https://api.example.com', fake.apiUrl)}`,
        };
        await (options.page ?? page).goto(fake.portalUrl + address);
      },
    });
    await fake.stop();
  },
});

/** Values that a page of `clientPage` has put on its window. */
export async function readLog(page: Page): Promise<string[]> {
  return page.evaluate(() => (window as unknown as { log: string[] }).log);
}

export { expect, version };
