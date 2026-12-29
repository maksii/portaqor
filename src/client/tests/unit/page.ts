// What the client needs from a browser and Node does not have, and the setup that every test shares.
import { after, afterEach, beforeEach } from 'node:test';
import { createClient, type Client, type ClientOptions } from '../../src/index.ts';
import { times } from '../../src/time.ts';
import { fakePortaqor, type FakePortaqor } from '../../testing/index.ts';

const events = new EventTarget();
export const page = Object.assign(new EventTarget(), { visibilityState: 'visible', hasFocus: () => true });
/** Errors that the browser would show in its console. */
export const reported: unknown[] = [];

Object.assign(globalThis, {
  document: page,
  addEventListener: events.addEventListener.bind(events),
  reportError: (error: unknown) => reported.push(error),
  location: { origin: '' },
});

export function input(name = 'keydown'): void {
  events.dispatchEvent(new Event(name));
}

export function show(state: 'visible' | 'hidden'): void {
  page.visibilityState = state;
  page.dispatchEvent(new Event('visibilitychange'));
}

export let fake: FakePortaqor;
const clients: Client[] = [];
const originalTimes = { ...times };
const originalRandom = Math.random;

/** Starts a new server before every test and closes everything after it. */
export function setup(): void {
  beforeEach(async () => {
    fake = await fakePortaqor();
    Object.assign(location, { origin: fake.portalUrl });
    page.visibilityState = 'visible';
    reported.length = 0;
    Object.assign(times, originalTimes, { retry: 10, reconnect: 20, reconnectMost: 60, gather: 5, refill: 5 });
  });
  afterEach(async () => {
    Math.random = originalRandom;
    clients.splice(0).forEach(client => client.close());
    await fake.stop();
  });
  after(() => Object.assign(times, originalTimes));
}

export function connect(options: Partial<ClientOptions> = {}): Client {
  const client = createClient({ url: fake.apiUrl, site: 'customers', clientId: 'portaqor', ...options });
  clients.push(client);
  return client;
}

/** Asks who is signed in and sends nothing else. */
export async function signIn(client: Client): Promise<void> {
  await client.tabStore('nothing', () => ({ getItem: () => null, setItem() {}, removeItem() {} })).get();
}

/** Waits until the condition holds, at most three seconds. */
export async function until(condition: () => unknown, what = condition.toString()): Promise<void> {
  const end = performance.now() + 3000;
  while (!condition()) {
    if (performance.now() > end) {
      throw new Error(`Did not happen: ${what}`);
    }
    await wait(2);
  }
}

export function wait(milliseconds: number): Promise<void> {
  return new Promise(done => setTimeout(done, milliseconds));
}

/** Simulate a browser saving or restoring the page without unloading its JavaScript. */
export function navigation(type: 'pagehide' | 'pageshow', persisted = true): void {
  events.dispatchEvent(Object.assign(new Event(type), { persisted }));
}
