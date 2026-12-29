// A page in Node: the real browser client of src/client, with what Node lacks. It writes everything that the page is told to the standard output,
// one JSON array in each line. Settings: { api, site, portal, clientId, cookie, information, scopes, jobs, shows, times }.
// The test can call the client: it writes [number, method, ...arguments] in a line and gets ["done", number, result] or ["failed", number, code].
import { createRequire } from 'node:module';
import { createInterface } from 'node:readline';
import { signalR } from '../../../src/client/src/browser.ts';
import { createClient, PortaqorError, type Following, type Topics } from '../../../src/client/src/index.ts';
import { times } from '../../../src/client/src/time.ts';

const settings = JSON.parse(process.argv[2]!);
const print = (...line: unknown[]) => console.log(JSON.stringify(line));

Object.assign(times, settings.times);
Object.assign(globalThis, {
  document: Object.assign(new EventTarget(), { visibilityState: 'visible' }),
  addEventListener: () => undefined,
  reportError: (error: unknown) => print('error', String(error)),
  location: { origin: settings.portal },
});

// A browser sends the cookie of the portal and the origin of the page by itself.
const { fetch } = globalThis;
globalThis.fetch = (input, init) => {
  if (settings.signalR && String(input).endsWith('/events')) throw new Error('Unexpected HTTP events request.');
  const headers = new Headers(init?.headers);
  if (String(input).startsWith(settings.portal)) {
    headers.set('Cookie', settings.cookie);
  } else {
    headers.set('Origin', settings.portal);
  }
  return fetch(input, { ...init, headers });
};

const client = createClient({
  url: settings.api, site: settings.site, clientId: settings.clientId, information: settings.information,
  ...(settings.signalR && { liveTransport: signalR(createRequire(new URL('../../../src/client/package.json', import.meta.url))('@microsoft/signalr')) }),
});
// A page that shows one thing: it reads it whenever it is told to, and never two readings at the same time.
let reading = Promise.resolve();
const show = () => {
  if (settings.shows) {
    reading = reading.then(async () => print('shows', await client.run(settings.shows.name, settings.shows.input).catch(String)));
  }
};
const followed: Following[] = [];
const follow = (topics: Topics) =>
  void followed.push(client.follow(topics, {
    onJob: job => print('job', job.state, job.percent ?? null, job.result ?? null),
    onMode: mode => print('mode', mode),
    onReady: () => (print('ready'), show()),
    onReset: () => (print('reset'), show()),
    onChanged: ({ key }) => (print('changed', key), show()),
    onMessage: ({ type, data }) => print('message', type, data),
    onState: ({ name }) => print('state', name),
    onShownJobs: ({ jobs }) => print('shown', jobs),
    onRefused: topics => print('refused', topics),
    onEnd: error => print('end', error.code),
  }));
if (settings.scopes.length + settings.jobs.length > 0) {
  follow({ scopes: settings.scopes, jobs: settings.jobs });
}

type Attachment = { name: string; text: string } | null | undefined;
const options = (file: Attachment) => (file ? { file: new File([file.text], file.name) } : {});
const methods = {
  run: (name: string, input: unknown, file: Attachment) => client.run(name, input, options(file)),
  download: async (name: string, input: unknown) => {
    const file = await client.download(name, input);
    return { name: file.name, text: await file.text() };
  },
  startJob: async (type: string, input: unknown, file: Attachment) => {
    const { id } = await client.startJob(type, input, options(file));
    follow({ jobs: [id] });
    return id;
  },
  state: (id: string) => client.job(id).state(),
  sendInput: (id: string, name: string, value: unknown) => client.job(id).sendInput(name, value),
  setPresence: async (value: unknown) => followed.forEach(one => one.setPresence(value)),
  cancel: (id: string) => client.job(id).cancel(),
};

// The test closes the input when it is done.
createInterface({ input: process.stdin })
  .on('line', line => {
    const [number, method, ...values] = JSON.parse(line) as [number, keyof typeof methods, ...unknown[]];
    (methods[method] as (...values: unknown[]) => Promise<unknown>)(...values).then(
      result => print('done', number, result ?? null),
      (error: unknown) => print('failed', number, error instanceof PortaqorError ? error.code : String(error)),
    );
  })
  .on('close', () => process.exit(0));
