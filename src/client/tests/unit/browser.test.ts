import assert from 'node:assert/strict';
import { afterEach, beforeEach, test } from 'node:test';
import { browserCapabilities, followNotifications, installNotificationClicks, requestNotificationPermission } from '../../src/browser.ts';
import { bram } from '../../testing/index.ts';
import { connect, fake, navigation, reported, setup, until, wait } from './page.ts';

setup();

const type = 'review';
const topics = { notifications: [type] };
const describe = () => ({ title: 'Review', body: 'Open your inbox' });
const deliveries = () => fake.callsTo('notifications');
const settled = (verb: string) => deliveries().flatMap(call => call.json[verb] ?? []);
const notices: Banner[] = [];
const badges: string[] = [];
let requested = 0;

class Banner extends EventTarget {
  static permission: NotificationPermission;
  static async requestPermission() {
    requested++;
    return 'granted';
  }
  readonly options: NotificationOptions;
  closed = 0;
  constructor(_title: string, options: NotificationOptions) {
    super();
    this.options = options;
    notices.push(this);
  }
  close() {
    this.closed++;
    this.dispatchEvent(new Event('close'));
  }
}

function enqueue() {
  const item = { type, data: 'private', deliveryId: crypto.randomUUID(), lease: crypto.randomUUID() };
  const pending = [item];
  fake.onNotifications = call => ({
    json: { notifications: call.json.subscriptions ? pending.splice(0) : [], leaseSeconds: 30 },
  });
  return item;
}

beforeEach(() => {
  requested = notices.length = badges.length = 0;
  Banner.permission = 'granted';
  Object.assign(globalThis, { isSecureContext: true, Notification: Banner });
  Object.assign(navigator, {
    userActivation: { isActive: false },
    async setAppBadge() { badges.push('set'); },
    async clearAppBadge() { badges.push('clear'); },
  });
});

afterEach(() => {
  for (const key of ['Notification', 'isSecureContext', 'clients']) Reflect.deleteProperty(globalThis, key);
  for (const key of ['userActivation', 'serviceWorker', 'setAppBadge', 'clearAppBadge']) Reflect.deleteProperty(navigator, key);
});

test('only an explicit request during a gesture can prompt, and only while undecided', async () => {
  Banner.permission = 'default';
  Object.assign(globalThis, { isSecureContext: false });
  assert.deepEqual(browserCapabilities(), { notifications: 'unsupported', serviceWorker: false, badge: false });
  assert.equal(await requestNotificationPermission(), 'unsupported');
  Object.assign(globalThis, { isSecureContext: true });
  assert.equal(await requestNotificationPermission(), 'default');
  Object.assign(navigator.userActivation, { isActive: true });
  for (const permission of ['denied', 'granted'] as const) {
    Banner.permission = permission;
    assert.equal(await requestNotificationPermission(), permission);
  }
  assert.equal(requested, 0);
  Banner.permission = 'default';
  assert.equal(await requestNotificationPermission(), 'granted');
  assert.equal(requested, 1);
});

test('blocked browser properties still allow an asynchronous in-page presentation', async () => {
  const item = enqueue();
  const blocked = () => { throw new DOMException('Unavailable'); };
  Object.defineProperty(globalThis, 'Notification', { configurable: true, get: blocked });
  Object.defineProperty(navigator, 'serviceWorker', { configurable: true, get: blocked });
  assert.equal(browserCapabilities().notifications, 'unsupported');
  let done!: () => void;
  const seen: string[] = [];
  followNotifications(connect(), topics, {
    describe,
    async fallback(message, notice) {
      seen.push(notice.title + ' ' + message.data);
      await new Promise<void>(resolve => { done = resolve; });
    },
  });
  await until(() => seen.length);
  assert.deepEqual(settled('acknowledge'), []);
  done();
  await until(() => settled('acknowledge').length);
  assert.deepEqual(settled('acknowledge'), [item.lease]);
  assert.deepEqual(seen, ['Review private']);
  assert.deepEqual(badges, []);
});

test('a failed fallback releases the lease, and a later attempt can succeed', async () => {
  const item = enqueue();
  const error = new Error('Try again');
  let attempts = 0;
  followNotifications(connect(), topics, {
    describe, native: () => false,
    async fallback() { if (!attempts++) throw error; },
  });
  await until(() => settled('release').length);
  assert.deepEqual(settled('release'), [item.lease]);
  assert.deepEqual(reported, [error]);
  const next = { ...item, lease: crypto.randomUUID() };
  fake.onNotifications = call => ({ json: { notifications: call.json.subscriptions ? [next] : [], leaseSeconds: 30 } });
  fake.lastStream.send('notice', {});
  await until(() => settled('acknowledge').length);
  assert.deepEqual(settled('acknowledge'), [next.lease]);
  assert.equal(attempts, 2);
  assert.equal(notices.length, 0);
});

test('worker display failure tries desktop, waits for show, and handles a click once', async () => {
  const item = enqueue();
  let attempts = 0;
  const registration = { active: {}, async showNotification() { attempts++; throw new Error('Unavailable'); } };
  Object.assign(navigator, { serviceWorker: Object.assign(new EventTarget(), { getRegistration: async () => registration }) });
  let clicks = 0;
  const binding = followNotifications(connect(), topics, {
    describe, badge: true, fallback: () => assert.fail(), onClick() { clicks++; },
  });
  await until(() => notices.length);
  assert.equal(attempts, 1);
  const banner = notices[0]!;
  assert.deepEqual(banner.options, { body: describe().body, tag: 'portaqor:' + item.deliveryId });
  assert.deepEqual(settled('acknowledge'), []);
  banner.dispatchEvent(new Event('show'));
  await until(() => settled('acknowledge').length);
  assert.deepEqual(badges, ['set']);
  banner.dispatchEvent(new Event('click'));
  banner.dispatchEvent(new Event('click'));
  await binding.clearBadge();
  binding.close();
  assert.equal(clicks, 1);
  assert.equal(banner.closed, 1);
  assert.deepEqual(badges, ['set', 'clear']);
});

test('session loss during display closes the pending banner once and prevents late callbacks', async () => {
  enqueue();
  let called = 0;
  const client = connect();
  const binding = followNotifications(client, topics, {
    describe, badge: true, fallback() { called++; }, onClick() { called++; }, onEnd() {},
  });
  await until(() => notices.length);
  client.endSession();
  const banner = notices[0]!;
  for (const name of ['show', 'error', 'click']) banner.dispatchEvent(new Event(name));
  await wait(10);
  assert.ok(binding.signal.aborted);
  assert.equal(banner.closed, 1);
  assert.equal(called, 0);
  assert.deepEqual(badges, []);
});

test('worker metadata contains only an opaque click ID and cleanup skips newer attempts and other apps', async () => {
  const item = enqueue();
  const closed: string[] = [];
  let fields!: NotificationOptions;
  const registration = {
    active: {},
    async showNotification(_title: string, options: NotificationOptions) { fields = options; },
    async getNotifications() {
      return [
        { ...fields, close() { closed.push('own'); } },
        { ...fields, data: { portaqorClick: crypto.randomUUID() }, close() { closed.push('retry'); } },
        { close() { closed.push('other'); } },
      ];
    },
  };
  Object.assign(navigator, { serviceWorker: Object.assign(new EventTarget(), { getRegistration: async () => registration }) });
  const binding = followNotifications(connect(), topics, {
    describe: () => ({ title: 'Review', silent: true, data: item, icon: 'https://example.com' }),
    fallback: () => assert.fail(),
  });
  await until(() => settled('acknowledge').length);
  assert.equal(typeof fields.data.portaqorClick, 'string');
  assert.deepEqual(fields, { tag: 'portaqor:' + item.deliveryId, silent: true, data: { portaqorClick: fields.data.portaqorClick } });
  assert.equal(JSON.stringify(fields).includes(item.lease), false);
  navigation('pagehide', true);
  assert.equal(binding.signal.aborted, false);
  navigation('pagehide', false);
  await until(() => closed.length);
  assert.deepEqual(closed, ['own']);
});

test('worker ignores unrelated notifications and focuses only the responding window', async t => {
  const events = new EventTarget();
  t.mock.method(globalThis, 'addEventListener', events.addEventListener.bind(events));
  const focused: number[] = [];
  const received: unknown[] = [];
  const clients = [0, 1].map(index => ({
    postMessage(data: unknown, [port]: MessagePort[]) {
      received.push(data);
      port!.postMessage(index === 1);
    },
    async focus() { focused.push(index); },
  }));
  Object.assign(globalThis, { clients: { matchAll: async () => clients } });
  installNotificationClicks();
  installNotificationClicks();
  let closed = 0;
  let task: Promise<unknown> | undefined;
  function click(tag: string, data: unknown) {
    events.dispatchEvent(Object.assign(new Event('notificationclick'), {
      notification: { tag, data, close: () => closed++ },
      waitUntil(work: Promise<unknown>) { task = work; },
    }));
  }
  const id = crypto.randomUUID();
  click('other', { portaqorClick: id });
  click('portaqor:abc', {});
  assert.equal(closed, 0);
  assert.equal(task, undefined);
  click('portaqor:abc', { portaqorClick: id, ignored: 'unrelated' });
  await task;
  assert.equal(closed, 1);
  assert.deepEqual(received, [{ portaqorClick: id }, { portaqorClick: id }]);
  assert.deepEqual(focused, [1]);
});

test('a custom presentation can handle a message or leave it to the built-in path', async () => {
  const item = enqueue();
  const events: string[] = [];
  let done!: () => void;
  const binding = followNotifications(connect(), topics, {
    describe, native: false,
    async present(message, notice, signal) {
      assert.equal(binding.signal, signal);
      events.push(notice.title);
      if (!message.deliveryId) return false;
      await new Promise<void>(resolve => { done = resolve; });
      return true;
    },
    fallback(message) { events.push(String(message.data)); },
  });
  await until(() => events.length);
  assert.deepEqual(settled('acknowledge'), []);
  done();
  await until(() => settled('acknowledge').length);
  assert.deepEqual(settled('acknowledge'), [item.lease]);
  fake.lastStream.send('message', { type, data: 'news' }, '2');
  await until(() => events.length === 3);
  assert.deepEqual(events, ['Review', 'Review', 'news']);
});

test('a slow host cannot trigger fallback or badging after cancellation', async () => {
  enqueue();
  const parent = new AbortController();
  let active: AbortSignal | undefined;
  let done!: () => void;
  let calls = 0;
  followNotifications(connect(), topics, {
    describe, badge: true, signal: parent.signal,
    async present(_message, _notice, signal) {
      active = signal;
      await new Promise<void>(resolve => { done = resolve; });
      return false;
    },
    fallback() { calls++; },
  });
  await until(() => active);
  parent.abort();
  done();
  await until(() => settled('release').length);
  assert.ok(active?.aborted);
  assert.equal(calls, 0);
  assert.deepEqual(badges, []);
  assert.equal(notices.length, 0);
});

test('a stalled worker that already displayed its notice is cleaned up before it settles', async t => {
  const item = enqueue();
  const timeout = AbortSignal.timeout;
  const deadline = new AbortController();
  t.mock.method(AbortSignal, 'timeout', (ms: number) =>
    ms === 5000 && !deadline.signal.aborted ? deadline.signal : timeout(ms));
  let visible: NotificationOptions | undefined;
  const registration = {
    active: {},
    async showNotification(_title: string, options: NotificationOptions) {
      visible = options;
      await new Promise(() => {});
    },
    async getNotifications() {
      return visible ? [{ ...visible, close() { visible = undefined; } }] : [];
    },
  };
  Object.assign(navigator, { serviceWorker: Object.assign(new EventTarget(), { getRegistration: async () => registration }) });
  followNotifications(connect(), topics, { describe, fallback: () => assert.fail() });
  await until(() => visible);
  deadline.abort();
  await until(() => notices.length);
  notices[0]!.dispatchEvent(new Event('show'));
  await until(() => settled('acknowledge').length);
  assert.deepEqual(settled('acknowledge'), [item.lease]);
  assert.equal(visible, undefined);
});

test('a late worker cannot keep renewing a lease or leave a stale duplicate', async t => {
  const item = enqueue();
  const timeout = AbortSignal.timeout;
  t.mock.method(AbortSignal, 'timeout', (ms: number) => timeout(ms === 5000 ? 20 : ms));
  let finish!: () => void;
  let closed = false;
  let fields: NotificationOptions | undefined;
  const registration = {
    active: {},
    async showNotification(_title: string, options: NotificationOptions) {
      await new Promise<void>(resolve => { finish = resolve; });
      fields = options;
    },
    async getNotifications() { return fields ? [{ ...fields, close() { closed = true; } }] : []; },
  };
  Object.assign(navigator, { serviceWorker: Object.assign(new EventTarget(), { getRegistration: async () => registration }) });
  followNotifications(connect(), topics, { describe, fallback: () => assert.fail() });
  await until(() => notices.length);
  notices[0]!.dispatchEvent(new Event('show'));
  await until(() => settled('acknowledge').length);
  assert.deepEqual(settled('acknowledge'), [item.lease]);
  finish();
  await until(() => closed);
});

test('a click handler that fails after sign-out cannot call the old view', async () => {
  enqueue();
  const client = connect();
  let reject!: (error: Error) => void;
  const errors: unknown[] = [];
  followNotifications(client, topics, {
    describe, fallback: () => assert.fail(), onEnd() {}, onError(error) { errors.push(error); },
    async onClick() { await new Promise<void>((_, fail) => { reject = fail; }); },
  });
  await until(() => notices.length);
  notices[0]!.dispatchEvent(new Event('show'));
  await until(() => settled('acknowledge').length);
  notices[0]!.dispatchEvent(new Event('click'));
  client.endSession();
  reject(new Error('Closed'));
  await wait(0);
  assert.deepEqual(errors, []);
});

test('badge cleanup from a previous account cannot clear the new account’s dot', async () => {
  const first = connect();
  let finish!: () => void;
  Object.assign(navigator, {
    async setAppBadge() {
      badges.push('set');
      if (badges.length === 1) await new Promise<void>(resolve => { finish = resolve; });
    },
  });
  const options = { describe, badge: true, native: false, fallback() {}, onEnd() {} };
  enqueue();
  followNotifications(first, topics, options);
  await until(() => badges.length);
  first.endSession();
  fake.user = bram;
  const next = enqueue();
  followNotifications(connect(), topics, options);
  await until(() => settled('acknowledge').includes(next.lease));
  finish();
  await until(() => badges.length === 3);
  assert.deepEqual(badges, ['set', 'clear', 'set']);
});

test('a worker click during presentation prevents a duplicate and a stale badge', async () => {
  const item = enqueue();
  let data: unknown;
  let fail!: (error: Error) => void;
  const registration = {
    active: {},
    async showNotification(_title: string, options: NotificationOptions) {
      data = options.data;
      await new Promise<void>((_, reject) => { fail = reject; });
    },
  };
  const worker = Object.assign(new EventTarget(), { getRegistration: async () => registration });
  Object.assign(navigator, { serviceWorker: worker });
  let clicks = 0;
  followNotifications(connect(), topics, {
    describe, badge: true, fallback: () => assert.fail(), onClick() { clicks++; },
  });
  await until(() => data);
  worker.dispatchEvent(new MessageEvent('message', { data }));
  fail(new Error('Late failure'));
  await until(() => settled('acknowledge').length || notices.length);
  assert.equal(clicks, 1);
  assert.equal(notices.length, 0);
  assert.deepEqual(settled('acknowledge'), [item.lease]);
  assert.deepEqual(badges, []);
});

for (const stage of ['lookup', 'display']) {
  test(`native opt-out during worker ${stage} leaves only the in-page fallback`, async () => {
    const item = enqueue();
    let enabled = true, attempts = 0, fallback = 0;
    const registration = {
      active: {},
      async showNotification() {
        attempts++;
        Banner.permission = 'denied';
        throw new Error('Permission revoked');
      },
    };
    Object.assign(navigator, { serviceWorker: Object.assign(new EventTarget(), {
      async getRegistration() {
        if (stage === 'lookup') enabled = false;
        return registration;
      },
    }) });
    followNotifications(connect(), topics, { describe, native: () => enabled, fallback() { fallback++; } });
    await until(() => settled('acknowledge').length || notices.length);
    assert.equal(attempts, stage === 'lookup' ? 0 : 1);
    assert.equal(notices.length, 0);
    assert.equal(fallback, 1);
    assert.deepEqual(settled('acknowledge'), [item.lease]);
  });
}

test('retrying failed sign-out cleanup cannot clear a replacement account’s badge', async () => {
  const first = connect();
  let failed = false;
  Object.assign(navigator, {
    async clearAppBadge() {
      if (!failed) {
        failed = true;
        throw new Error('Unavailable');
      }
      badges.push('clear');
    },
  });
  const options = { describe, badge: true, native: false, fallback() {}, onEnd() {} };
  enqueue();
  const previous = followNotifications(first, topics, options);
  await until(() => badges.length);
  first.endSession();
  await until(() => failed);
  fake.user = bram;
  enqueue();
  const current = followNotifications(connect(), topics, options);
  await until(() => badges.length === 2);
  await previous.clearBadge();
  assert.deepEqual(badges, ['set', 'set']);
  await current.clearBadge();
  assert.deepEqual(badges, ['set', 'set', 'clear']);
});

test('focusing a window can end the session before its click handler runs', async t => {
  const client = connect();
  Object.assign(globalThis, { window: { focus() { client.endSession(); } } });
  t.after(() => { Reflect.deleteProperty(globalThis, 'window'); });
  enqueue();
  let clicks = 0;
  const binding = followNotifications(client, topics, {
    describe, onClick() { clicks++; }, fallback: () => assert.fail(), onEnd() {},
  });
  await until(() => notices.length);
  const banner = notices[0]!;
  banner.dispatchEvent(new Event('show'));
  await until(() => settled('acknowledge').length);
  banner.dispatchEvent(new Event('click'));
  assert.ok(binding.signal.aborted);
  assert.equal(clicks, 0);
});
