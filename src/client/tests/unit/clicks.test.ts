import assert from 'node:assert/strict';
import { test } from 'node:test';
import { installNotificationClicks } from '../../src/clicks.ts';

test('a failed or stalled window lookup or focus cannot keep a notification click alive', { timeout: 3000 }, async t => {
  const events = new EventTarget();
  let contacts = 0, focuses = 0;
  const owner = {
    postMessage(_data: unknown, [port]: MessagePort[]) {
      contacts++;
      port!.postMessage(true);
      port!.close();
    },
    focus() {
      focuses++;
      return new Promise(() => {});
    },
  };
  let finish!: (windows: typeof owner[]) => void;
  let lookup = 0;
  const clients = {
    async matchAll() {
      if (++lookup === 1) throw new Error('Unavailable');
      if (lookup === 2) return new Promise(resolve => { finish = resolve; });
      return [owner];
    },
  };
  Object.assign(globalThis, { clients, addEventListener: events.addEventListener.bind(events) });
  t.after(() => {
    Reflect.deleteProperty(globalThis, 'clients');
    Reflect.deleteProperty(globalThis, 'addEventListener');
  });
  installNotificationClicks();
  function click() {
    let task: Promise<unknown> | undefined;
    events.dispatchEvent(Object.assign(new Event('notificationclick'), {
      notification: { tag: 'portaqor:test', data: { portaqorClick: crypto.randomUUID() }, close() {} },
      waitUntil(work: Promise<unknown>) { task = work; },
    }));
    assert.ok(task);
    return task;
  }
  await click();
  await Promise.all([click(), click()]);
  finish([owner]);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(contacts, 1);
  assert.equal(focuses, 1);
});
