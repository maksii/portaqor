// Load for the upgrade test (ComposeTests): pages of the sample in a browser, with whatever browser client the portals serve, write and follow without a
// pause while the test replaces the instances. Every write is remembered, so that at the end each one can be counted in Dataverse.
// A call counts as failed only when the client gives up: the client's own repeats are what a page does.
// The test writes the name of the current step into /tmp/signal/phase, asks for a burst of imports with /tmp/signal/burst and ends with /tmp/signal/stop.
import fs from 'node:fs';
import { chromium } from '/repo/src/client/node_modules/playwright-core/index.mjs';
import { dataverse, environment } from '/repo/samples/environment/tools.mjs';

const portal = environment.organizations.main.portals.customers.origin;
const tag = Math.random().toString(36).slice(2, 6).toUpperCase();
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const signal = (name) => `/tmp/signal/${name}`;
const phase = () => { try { return fs.readFileSync(signal('phase'), 'utf8').trim(); } catch { return 'start'; } };

async function until(what, check, seconds = 120) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await sleep(250)) if (await check()) return;
  throw new Error(`Not ${what} after ${seconds} seconds.`);
}

const browser = await chromium.launch();
const clientVersions = new Set();
const pageErrors = [];
/** Answers of 500 and above, so that a failure can be traced: the client repeats most of them. */
const refused = [];

/** A page of the sample, signed in, with the client of that page at hand and a record of what it did. */
async function open(person, name, address) {
  const context = await browser.newContext();
  const page = await context.newPage();
  page.on('pageerror', (error) => pageErrors.push(`${person}: ${error.message}`));
  page.on('response', async (response) => {
    if (response.status() < 500) return;
    refused.push({
      who: person, at: new Date().toISOString(), path: new URL(response.url()).pathname, status: response.status(),
      retryAfter: response.headers()['retry-after'] ?? null, body: (await response.text().catch(() => '')).slice(0, 300),
    });
  });
  page.on('request', (request) => { const version = request.headers()['portaqor-client']; if (version) clientVersions.add(version); });
  await page.goto(`${portal}/SignIn?returnUrl=${encodeURIComponent(address)}`);
  await page.getByRole('listitem').filter({ has: page.locator('strong', { hasText: new RegExp(`^${name} `) }) }).getByRole('button', { name: 'Sign in' }).click();
  await page.waitForURL((url) => url.pathname.replace(/\/$/, '') === address);
  await page.evaluate(async ([who, run]) => {
    const { portaqor } = await import('/sample.js');
    const load = window.load = { who, run, portaqor, phase: 'start', calls: {}, failures: [], titles: [], comments: [], jobs: [], states: {}, stop: false };
    load.call = async (name, work) => {
      try {
        const result = await work();
        load.calls[load.phase] = (load.calls[load.phase] ?? 0) + 1;
        return { result };
      } catch (error) {
        load.failures.push({ who, name, phase: load.phase, code: error.code ?? null, status: error.status ?? null, reference: error.reference ?? null, message: String(error.message), at: new Date().toISOString() });
        return null;
      }
    };
  }, [person, tag]);
  return page;
}

const writers = [await open('ada', 'Ada', '/cases'), await open('bram', 'Bram', '/cases')];
const importer = await open('ada', 'Ada', '/orders');
const approver = await open('bram', 'Bram', '/orders');
const pages = [...writers, importer, approver];

// One case that both follow and both write about, so that each hears of the other through the live stream.
const shared = await writers[0].evaluate(async () => {
  const { items } = await window.load.portaqor.run('case.list', { search: '' });
  return items.find((row) => row.smp_number === 'C-1002').smp_caseid;
});

for (const page of writers) {
  await page.evaluate((shared) => {
    const load = window.load, { portaqor, who, run } = load;
    portaqor.follow({ scopes: [{ name: 'case', key: shared }] }, {
      async onMessage({ type, scope, key }) {
        if (!load.expectedComment || type !== 'comment' || scope !== 'case' || key !== shared) return;
        // The released host sends only the author's ID. Read the text with this reader's own rights.
        const read = await load.call('case.comments', () => portaqor.run('case.comments', { caseId: shared }));
        if (read?.result.items.some((item) => !item.mine && item.smp_text === load.expectedComment)) load.stillLive = true;
      },
      onEnd: (error) => load.failures.push({ who, name: 'follow', phase: load.phase, code: error.code, message: error.message }),
      onRefused: () => load.failures.push({ who, name: 'follow', phase: load.phase, code: 'refused' }),
    });
    load.writing = (async () => {
      for (let number = 1; !load.stop; number++) {
        const title = `Upgrade ${run} ${who} ${number}`;
        await load.call('case.list', () => portaqor.run('case.list', { search: '' }));
        const created = await load.call('case.create', () => portaqor.run('case.create', { title, description: '' }));
        if (created?.result) {
          const id = created.result.id;
          load.titles.push(title);
          const read = await load.call('case.read', () => portaqor.run('case.read', { id }));
          if (read?.result) await load.call('case.update', () => portaqor.run('case.update', { caseId: id, title, description: 'changed', version: read.result['@version'] }));
        }
        const text = `Comment ${run} ${who} ${number}`;
        if (await load.call('case.comment', () => portaqor.run('case.comment', { caseId: shared, text }))) load.comments.push(text);
        await new Promise((resolve) => setTimeout(resolve, 2500));
      }
    })();
  }, shared);
}

const account = await importer.evaluate(async () => (await window.load.portaqor.run('account.list', {})).items.find((entry) => entry.name.includes('North')).accountid);
let orderCount = 0;

/** Starts an import of the given number of orders as Ada and returns its ID. */
async function startImport(orders) {
  const numbers = Array.from({ length: orders }, () => `U${tag}-${++orderCount}`);
  return importer.evaluate(async ([account, numbers]) => {
    const load = window.load;
    const file = new File([numbers.map((number, index) => `${number};${index + 1}.50`).join('\n')], 'orders.csv', { type: 'text/csv' });
    const started = await load.call('orders.import', () => load.portaqor.startJob('orders.import', { accountId: account, dryRun: false }, { file }));
    if (!started) return null;
    const job = started.result;
    load.jobs.push({ id: job.id, numbers });
    job.finished((state) => { load.states[job.id] = state.state; }).then(
      (state) => { load.states[job.id] = state.state; },
      (error) => load.failures.push({ who: load.who, name: 'job.finished', phase: load.phase, code: error.code, message: error.message }));
    return job.id;
  }, [account, numbers]);
}

const approve = (id) => approver.evaluate((id) => window.load.call('approve', () => window.load.portaqor.job(id).sendInput('approval', { accepted: true, comment: null })), id);
const states = () => importer.evaluate(() => window.load.states);
const unfinished = async (ids) => { const all = await states(); return ids.filter((id) => !['succeeded', 'partly_succeeded', 'failed', 'cancelled', 'denied'].includes(all[id])); };

// One import resumes on the new hosts. Three others wait until after rollback.
const crossing = await startImport(3);
if (!crossing) throw new Error('Could not start the import that must resume on the new hosts.');
const held = [await startImport(3), await startImport(3), await startImport(3)];
if (held.some((id) => !id)) throw new Error('Could not start all three imports that must wait until rollback.');
await until('all four imports waiting for approval', async () => {
  const current = await states();
  return [crossing, ...held].every((id) => current[id] === 'waiting');
}, 60);
const flowing = [];
const due = [];
console.log(`ready ${crossing}`);

let bursts = 0, last = 0;
while (!fs.existsSync(signal('stop'))) {
  const current = phase();
  for (const page of pages) await page.evaluate((current) => { window.load.phase = current; }, current);
  if (fs.existsSync(signal('approve'))) {
    fs.rmSync(signal('approve'));
    if (!await approve(crossing)) throw new Error('Could not approve the import on the new hosts.');
  }
  const open = await unfinished(flowing);
  if (fs.existsSync(signal('burst'))) {
    // Two of them run and the rest waits for a slot: each contact has two running jobs at most. The simulation is not a Dataverse and writes fast, so
    // the imports need some rows: with fewer the queue is empty before the test has seen it.
    fs.rmSync(signal('burst'));
    bursts++;
    for (const id of await Promise.all(Array.from({ length: 6 }, () => startImport(60)))) if (id) { flowing.push(id); await approve(id); }
  } else if (Date.now() - last > 4000 && open.length < 6) {
    last = Date.now();
    const id = await startImport(5);
    if (id) { flowing.push(id); due.push({ id, at: Date.now() + 2000 }); }
  }
  while (due.length > 0 && due[0].at <= Date.now()) await approve(due.shift().id);
  await sleep(300);
}

// The end: nothing new is started, what waits is answered, and everything has to finish.
for (const page of pages) await page.evaluate(async () => { window.load.phase = 'end'; window.load.stop = true; await window.load.writing; });
for (const { id } of due) await approve(id);
for (const id of held) await approve(id);
const all = [crossing, ...held, ...flowing];
let unfinishedAtEnd = [];
try {
  await until('every import finished', async () => (await unfinished(all)).length === 0, 180);
} catch {
  unfinishedAtEnd = await unfinished(all);
}

// The stream that was opened before the first change still delivers after the last one.
const lastComment = `Comment ${tag} last`;
await writers[0].evaluate((text) => { window.load.expectedComment = text; }, lastComment);
await writers[1].evaluate(async ([caseId, text]) => {
  const load = window.load;
  if (await load.call('case.comment', () => load.portaqor.run('case.comment', { caseId, text }))) load.comments.push(text);
}, [shared, lastComment]);
let stillLive = true;
try {
  await until('the last comment on the other page', () => writers[0].evaluate(() => window.load.stillLive), 60);
} catch {
  stillLive = false;
}

const loads = [];
for (const page of pages) loads.push(await page.evaluate(() => { const { portaqor, call, writing, ...rest } = window.load; return rest; }));

/** How often each of the expected values is stored in Dataverse. */
async function counts(set, column, start, expected) {
  const response = await dataverse('setup', `${set}?$select=${column}&$filter=startswith(${column},'${start}')`);
  if (!response.ok) throw new Error(`${set}: ${response.status} ${await response.text()}`);
  const body = await response.json();
  if (body['@odata.nextLink']) throw new Error(`${set}: more than one page`);
  const found = new Map();
  for (const row of body.value) found.set(row[column], (found.get(row[column]) ?? 0) + 1);
  return { expected: expected.length, missing: expected.filter((value) => !found.has(value)), twice: [...found].filter(([, count]) => count > 1).map(([value]) => value) };
}

const jobs = loads.flatMap((load) => load.jobs);
const report = {
  clientVersions: [...clientVersions],
  pageErrors,
  bursts,
  stillLive,
  failures: loads.flatMap((load) => load.failures),
  // Only when something failed, and only for the calls that did: the whole list is long.
  refused: loads.some((load) => load.failures.length > 0)
    ? refused.filter((answer) => loads.some((load) => load.failures.some((failure) => Math.abs(Date.parse(failure.at) - Date.parse(answer.at)) < 20_000)))
    : [],
  calls: loads.reduce((sum, load) => { for (const [name, count] of Object.entries(load.calls)) sum[name] = (sum[name] ?? 0) + count; return sum; }, {}),
  held,
  jobs: jobs.map((job) => job.id),
  notSucceeded: Object.entries(await states()).filter(([, state]) => state !== 'succeeded').map(([id, state]) => `${id} ${state}`),
  unfinishedAtEnd,
  cases: await counts('smp_cases', 'smp_title', `Upgrade ${tag} `, loads.flatMap((load) => load.titles)),
  comments: await counts('smp_comments', 'smp_text', `Comment ${tag} `, loads.flatMap((load) => load.comments)),
  orders: await counts('smp_orders', 'smp_number', `U${tag}-`, jobs.flatMap((job) => job.numbers)),
};
console.log(`REPORT ${JSON.stringify(report)}`);
await browser.close();
