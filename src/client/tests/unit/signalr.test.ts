import assert from 'node:assert/strict';
import { test } from 'node:test';
import * as microsoft from '@microsoft/signalr';
import { signalR, type SignalRClient } from '../../src/browser.ts';
import { version } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { ada, bram } from '../../testing/index.ts';
import { connect, fake, reported, setup, until, wait } from './page.ts';

setup();

type Chunk = { status: number; data: string; retryAfter?: string };
type Observer<T> = { next(value: T): void; error(): void; complete(): void };
type Invocation = {
  site: string;
  client: string;
  authorization: string | null;
  jobKey: string | null;
  information: string | null;
  body: string;
};
const scopes = [{ name: 'case', key: ada }];
const ready = 'id: 10\nevent: ready\ndata: {"refused":[]}\n\n';

/** A recording SDK with the same public signatures as the SignalR builder and stream. */
function sdk(start = async () => {}, stop = async () => {}) {
  const calls: { url: string; options: object; level: number; stopped: number; method?: string; input?: Invocation; observer?: Observer<Chunk> }[] = [];
  class HubConnectionBuilder {
    readonly call: typeof calls[number] = { url: '', options: {}, level: -1, stopped: 0 };
    withUrl(url: string, options: object) {
      Object.assign(this.call, { url, options });
      return this;
    }
    configureLogging(level: number) {
      this.call.level = level;
      return this;
    }
    build() {
      const { call } = this;
      calls.push(call);
      return {
        start,
        async stop() { call.stopped++; await stop(); },
        stream<T>(method: string, input: unknown) {
          return { subscribe(observer: Observer<T>) { Object.assign(call, { method, input, observer }); } };
        },
      };
    }
  }
  const client = { HubConnectionBuilder, HttpTransportType: { WebSockets: 1 }, LogLevel: { None: 6 } };
  return { client, calls };
}

test('SignalR uses one direct socket, shares the live parser and resumes after the last delivered event', async () => {
  const { calls, client } = sdk();
  const liveTransport = signalR(client);
  const connection = connect({ url: fake.apiUrl + '/api/', liveTransport, information: { page: '/orders/' } });
  const log: string[] = [];
  const following = connection.follow({ scopes }, {
    onReady: () => log.push('ready'),
    onChanged: change => log.push(change.key),
    onMode: mode => log.push(mode),
  });
  const duplicate = connection.follow({ scopes }, {});
  await until(() => calls[0]?.observer);
  const first = calls[0]!;
  assert.equal(first.url, fake.apiUrl + '/api/v1/signalr');
  assert.deepEqual(first.options, { transport: 1, skipNegotiation: true, withCredentials: false });
  assert.equal(first.level, 6);
  assert.equal(first.method, 'Follow');
  assert.equal(first.input?.site, 'customers');
  assert.equal(first.input?.client, version);
  assert.equal(first.input?.information, '{"page":"/orders/"}');
  assert.match(first.input?.authorization ?? '', /^Bearer /);
  assert.equal(first.input?.jobKey, null);
  assert.deepEqual(JSON.parse(first.input!.body), { jobs: [], scopes, after: null });
  first.observer!.next({ status: 200, data: ready + 'id: 11\nevent: cha' });
  first.observer!.next({ status: 200, data: 'nged\ndata: ' + JSON.stringify({ scope: 'case', key: ada }) + '\n\n' });
  await until(() => log.includes(ada));
  assert.deepEqual(log, ['live', 'ready', ada]);
  first.observer!.error();
  await until(() => calls[1]?.observer);
  assert.equal(first.stopped, 1);
  assert.equal(JSON.parse(calls[1]!.input!.body).after, '11');
  calls[1]!.observer!.next({ status: 200, data: ready });
  await until(() => log.at(-1) === 'live');
  duplicate.close();
  assert.equal(calls[1]?.stopped, 0);
  following.close();
  await until(() => calls[1]?.stopped);
  assert.equal(calls.length, 2);
  assert.equal(calls[1]?.stopped, 1);
  assert.equal(fake.callsTo('events').length, 0);
});

test('SignalR keeps a visitor key inside the invocation', async () => {
  const { calls, client } = sdk();
  const visitor = connect({ clientId: undefined, liveTransport: signalR(client) });
  const job = await visitor.startJob('case.report');
  const following = visitor.follow({ jobs: [job] }, {});
  await until(() => calls[0]?.observer);
  const first = calls[0]!;
  assert.equal(first.url, fake.apiUrl + '/v1/signalr');
  assert.deepEqual(first.options, { transport: 1, skipNegotiation: true, withCredentials: false });
  assert.equal(first.level, 6);
  assert.equal(first.input?.authorization, null);
  assert.equal(first.input?.jobKey, job.key);
  assert.deepEqual(JSON.parse(first.input!.body), { jobs: [job.id], scopes: [], after: null });
  assert.equal(fake.tokenRequests.length, 0);
  following.close();
  await until(() => first.stopped === 1);
  assert.equal(fake.callsTo('events').length, 0);
});

test('a SignalR refusal renews a contact token once and returns the host problem without another transport', async () => {
  const { calls, client } = sdk();
  const app = connect({ liveTransport: signalR(client) });
  const errors: string[] = [];
  app.follow({ scopes }, { onEnd: error => errors.push(error.code + ' ' + error.reference) });
  await until(() => calls[0]?.observer);
  calls[0]!.observer!.next({ status: 401, data: '{"code":"sign_in"}' });
  await until(() => calls[1]?.observer);
  assert.equal(fake.tokenRequests.length, 2);
  assert.notEqual(calls[0]!.input!.authorization, calls[1]!.input!.authorization);
  calls[1]!.observer!.next({ status: 403, data: '{"code":"denied","reference":"r1"}' });
  await until(() => errors.length);
  assert.deepEqual(errors, ['denied r1']);
  assert.deepEqual(calls.map(call => call.stopped), [1, 1]);
  assert.equal(fake.callsTo('events').length, 0);
});

test('SignalR preserves retry delays and refused topic indexes, never switching to Portaqor polling', async () => {
  const { calls, client } = sdk();
  const app = connect({ liveTransport: signalR(client) });
  const refused: unknown[] = [];
  const delays: number[] = [];
  const other = { name: 'case', key: bram };
  app.follow({ scopes: [...scopes, other] }, {
    onRefused: list => refused.push(...list),
    onMode: (_, error) => { if (error?.retryAfter) delays.push(error.retryAfter); },
  });
  await until(() => calls[0]?.observer);
  calls[0]!.observer!.next({ status: 429, retryAfter: '1', data: '{"code":"limited"}' });
  await until(() => delays.length);
  await wait(60);
  assert.equal(calls.length, 1);
  assert.deepEqual(delays, [1]);
  await until(() => calls[1]?.observer);
  calls[1]!.observer!.next({ status: 200, data: ready.replace('[]', '[1]') });
  await until(() => refused.length);
  assert.deepEqual(refused, [other]);
  assert.equal(fake.callsTo('events').length, 0);
});

test('closing while SignalR starts prevents an invocation after sign-out', async () => {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  const { calls, client } = sdk(() => pending);
  const app = connect({ liveTransport: signalR(client) });
  app.follow({ scopes }, {});
  await until(() => calls.length);
  app.endSession();
  await until(() => calls[0]?.stopped);
  release();
  await wait(20);
  assert.equal(calls[0]?.observer, undefined);
  assert.deepEqual(reported, []);
});

test('SignalR handles a rejected start, early completion and timeout without leaking a connection', async () => {
  let starts = 0;
  const { calls, client } = sdk(async () => { if (++starts === 1) throw Error('SDK message'); });
  times.ready = 150;
  const errors: string[] = [];
  const app = connect({ liveTransport: signalR(client) });
  app.follow({ scopes }, { onMode: (_, error) => { if (error) errors.push(error.message); } });
  await until(() => calls[1]?.observer);
  calls[1]!.observer!.complete();
  await until(() => calls[3]?.observer);
  app.close();
  await until(() => calls[3]?.stopped);
  assert.deepEqual(calls.map(call => call.stopped), [1, 1, 1, 1]);
  assert.equal(fake.callsTo('events').length, 0);
  assert.ok(!errors.includes('SDK message'));
  assert.deepEqual(reported, []);
});

test('the Microsoft SDK is accepted and an incomplete module fails immediately', () => {
  assert.equal(typeof signalR(microsoft), 'function');
  assert.throws(() => signalR({} as SignalRClient), TypeError);
});

test('SignalR bounds a slow reader and closes the hub on malformed opening status', async () => {
  const { calls, client } = sdk();
  const open = () => signalR(client)('https://api.example.com/v1/customers', new Headers(), '{}', new AbortController().signal);
  const opening = open();
  await until(() => calls[0]?.observer);
  calls[0]!.observer!.next({ status: 0, data: '' });
  await assert.rejects(opening);
  assert.equal(calls[0]?.stopped, 1);
  const next = open();
  await until(() => calls[1]?.observer);
  const observer = calls[1]!.observer!;
  const data = 'a'.repeat(8192);
  for (let index = 0; index < 129; index++) observer.next({ status: 200, data });
  const response = await next;
  await assert.rejects(response.text());
  assert.equal(calls[1]?.stopped, 1);
  observer.complete();
  assert.equal(calls[1]?.stopped, 1);
});

test('SignalR completion drains queued data and ignores late callbacks even when the SDK cannot stop cleanly', async () => {
  const { calls, client } = sdk(undefined, async () => { throw Error('stop failed'); });
  const transport = signalR(client);
  const open = () => transport('https://api.example.com/v1/customers', new Headers(), '{}', new AbortController().signal);
  const first = open();
  await until(() => calls[0]?.observer);
  const observer = calls[0]!.observer!;
  observer.next({ status: 200, data: ready });
  observer.complete();
  observer.error();
  observer.next({ status: 200, data: 'late' });
  assert.equal(await (await first).text(), ready);
  assert.equal(calls[0]?.stopped, 1);
  const second = open();
  await until(() => calls[1]?.observer);
  calls[1]!.observer!.next({ status: 200, data: null as unknown as string });
  await assert.rejects(second);
  assert.equal(calls[1]?.stopped, 1);
  assert.deepEqual(reported, []);
});
