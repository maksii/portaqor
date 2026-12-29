// What the tests share: where the system is, how somebody signs in, and what no page may ever do.
import { execFile, execFileSync } from 'node:child_process';
import { promisify } from 'node:util';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { environment } from '../../samples/environment/tools.mjs';
import { orderNumber } from './data.mjs';
import { proxyFor } from './ports.mjs';
import { test as base, expect } from './playwright.mjs';

export { expect };
export const portals = Object.fromEntries(Object.entries(environment.organizations).flatMap(([, organization]) =>
  Object.entries(organization.portals).map(([name, portal]) => [name, portal.origin])));
export const backend = environment.backend;
export const composeProxy = () => proxyFor(process.env.SAMPLE_PORTS ?? '81', backend);
export const main = environment.organizations.main;

/** First names only: a failure report must not hold the surnames of the invented people (a last step searches what the run writes). */
const PEOPLE = { ada: 'Ada', ada2: 'Ada', bram: 'Bram', cleo: 'Cleo', dario: 'Dario', petra: 'Petra' };

const axeFolder = process.env.PORTAQOR_TESTS_AXE;
const axeSource = axeFolder ? readFileSync(path.join(axeFolder, 'axe.min.js'), 'utf8') : undefined;

/** The accessibility rules that the page breaks. Empty without PORTAQOR_TESTS_AXE, which run.mjs says. */
export async function scan(page) {
  if (!axeSource) return [];
  // Evaluated by the test, not added to the page: the content security policy of the site stays as it is.
  await page.evaluate(`${axeSource}\n;undefined`);
  const { violations } = await page.evaluate(() =>
    globalThis.axe.run(document, { runOnly: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'] }));
  return violations.map(({ id, nodes }) =>
    `${id}: ${nodes.slice(0, 3).map((node) => `${node.html.slice(0, 160)} ${node.failureSummary.replaceAll('\n', ' ')}`).join(' / ')}`);
}

/** Arguments of "docker compose" for the running system, from run.mjs. */
const composeArguments = JSON.parse(process.env.PQ_COMPOSE ?? '[]');
export const compose = (...args) => execFileSync('docker', [...composeArguments, ...args], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
/** The same for a command that takes long, so that the browsers stay answered while it runs. */
export const composeLater = (...args) => promisify(execFile)('docker', [...composeArguments, ...args], { maxBuffer: 64 * 1024 * 1024 });

/** What the proxy in front of both instances logged: one line for each request, with its address. */
export const proxyLog = () => compose('logs', '--no-log-prefix', 'proxy');

/**
 * Gives a running portal a site setting that the sample does not have, as an editor would, and takes it away again with a
 * value of null. `reset` of the environment keeps it, so the test that sets it removes it.
 */
export async function portalSetting(portal, name, value) {
  const api = `${portals[portal]}/_sim/api`;
  const { csrf } = await (await fetch(`${api}/status`)).json();
  // Mirage saves its whole state. When the backend writes a record at the same moment, it applies nothing and says so,
  // and the change is to be sent again, as an editor would.
  for (let attempt = 1; ; attempt++) {
    const response = await fetch(`${api}/portal-settings${value === null ? `/${encodeURIComponent(name)}` : ''}`, {
      method: value === null ? 'DELETE' : 'POST', headers: { 'content-type': 'application/json', 'x-sim-csrf': csrf },
      body: value === null ? undefined : JSON.stringify({ name, value }),
    });
    if (response.ok) return;
    const answer = await response.text();
    if (attempt === 10 || response.status !== 409 || !answer.includes('Local state changed')) throw new Error(`The setting ${name} answered ${response.status}: ${answer}`);
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
}

/**
 * `open(person, path, options)` gives a page of its own in a context of its own, so each is another browser with another visitor.
 * After the test, no page may have had a script error or have broken the content security policy of its site.
 */
export const test = base.extend({
  open: async ({ browser }, use) => {
    const contexts = [];
    const problems = [];
    const open = async (person, address = '/cases', { portal = 'customers', context: given, ...options } = {}) => {
      const context = given ?? await browser.newContext(options);
      if (!given) {
        contexts.push(context);
        context.on('weberror', (error) => problems.push(`script error: ${error.error().message}`));
        context.on('console', (message) => {
          // The sign-in pages are the platform's and the identity provider's, here the simulator's own, not pages of the sample.
          const url = message.location().url;
          const simulated = /\/SignIn(\?|$)/.test(url) || url.startsWith(environment.organizations.main.staffAuthority.slice(0, 22));
          if (/content.security.policy/i.test(message.text()) && !simulated) problems.push(message.text().slice(0, 300));
        });
      }
      const page = await context.newPage();
      if (person) await signIn(page, person, address, portal);
      else await page.goto(portals[portal] + address);
      return page;
    };
    await use(open);
    for (const context of contexts) await context.close();
    expect.soft(problems, 'script errors and violations of the content security policy').toEqual([]);
  },
});

/** Signs a person in on the portal's sign-in page, the only way a visitor gets there, and comes back to the address. */
export async function signIn(page, person, address = '/cases', portal = 'customers') {
  await page.goto(`${portals[portal]}/SignIn?returnUrl=${encodeURIComponent(address)}`);
  await choose(page, person);
  await page.waitForURL((url) => url.pathname.replace(/\/$/, '') === address.split('?')[0]);
}

/** On the sign-in page: the person of the list. */
export async function choose(page, person) {
  await page.getByRole('listitem').filter({ has: page.locator('strong', { hasText: new RegExp(`^${PEOPLE[person]} `) }) })
    .getByRole('button', { name: 'Sign in' }).click();
}

/** Every request to the backend that the page makes, with its headers. */
export function calls(page) {
  const seen = [];
  page.on('request', (request) => {
    if (request.url().startsWith(backend)) seen.push({ url: request.url(), method: request.method(), headers: request.headers() });
  });
  return seen;
}

/**
 * Uploads a file on the page of orders and returns the entry of the import that this started. The account options and the
 * imports of before are loaded together, so choosing an option first means that the list is complete.
 */
export async function startImport(page, name, buffer, { dryRun = false } = {}) {
  await page.getByLabel('Account').selectOption({ label: 'Fernhollow North' });
  await page.getByLabel('Only check the file').setChecked(dryRun);
  await page.getByLabel('File', { exact: true }).setInputFiles({ name, mimeType: 'application/octet-stream', buffer });
  const jobs = page.locator('#jobs li');
  const before = await jobs.count();
  await page.getByRole('button', { name: dryRun ? 'Check the file' : 'Start the import' }).dblclick();
  await expect(jobs).toHaveCount(before + 1);
  return page.locator(`#jobs li[data-job="${await jobs.first().getAttribute('data-job')}"]`);
}

/**
 * Asks on the public page and returns the answer of the backend. All browsers of a run share one address, so the limit for
 * one address can be used up by the tests before: then this waits as long as the backend says and asks again.
 */
export async function askStatus(page, caseNumber, postcode, { button = 'Show the status', path = '/operations/case.status' } = {}) {
  await page.getByLabel('Case number').fill(caseNumber);
  await page.getByLabel('Postcode').fill(postcode);
  await page.getByLabel('Type the word "person"').fill('person');
  for (;;) {
    const answered = page.waitForResponse((response) => response.request().method() === 'POST' && response.url().endsWith(path));
    await page.getByRole('button', { name: button }).click();
    const response = await answered;
    const pause = Number(response.headers()['retry-after'] ?? 60);
    // A longer pause is the limit for one case number, which no test waits out.
    if (response.status() !== 429 || pause > 60) return response;
    await page.waitForTimeout(pause * 1000);
  }
}

/** A file with one order that no other run has used. */
export const orderNumberFile = () => ({ name: 'orders.csv', mimeType: 'text/csv', buffer: Buffer.from(`${orderNumber()};1\n`) });

/** Opens the dialog of the case with this number, found in the list. */
export async function openCase(page, number) {
  await page.locator('#cases tr').filter({ hasText: number }).getByRole('button').click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { level: 2 })).toHaveText(`Case ${number}`);
  return dialog;
}
