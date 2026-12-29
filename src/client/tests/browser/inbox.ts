import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import type { Client } from '../../src/index.ts';
import type { Call, FakePortaqor } from '../../testing/index.ts';
import { expect, readLog } from './portal.ts';

declare const portaqor: Client;
declare const log: string[];

type Subscription = { type: string; scope?: string; key?: string };
type Delivery = Subscription & { deliveryId: string; data: string };

/** A single user's inbox shared by every browser. Tests can advance lease expiry without a 30-second delay. */
export class Inbox {
  readonly #pending: Delivery[] = [];
  readonly #fake: FakePortaqor;
  #held: Promise<void> | undefined;
  readonly leased = new Map<string, Delivery>();
  readonly acknowledged: string[] = [];
  readonly released: string[] = [];
  claims = 0;

  constructor(fake: FakePortaqor) {
    this.#fake = fake;
    fake.onNotifications = this.#answer;
  }

  add(data: string, key?: string): string {
    const deliveryId = randomUUID();
    this.#pending.push({ deliveryId, type: 'review', data, ...(key ? { scope: 'case', key } : {}) });
    return deliveryId;
  }

  expire(): void {
    this.#pending.push(...this.leased.values());
    this.leased.clear();
  }

  hold(): () => void {
    let release = () => {};
    this.#held = new Promise<void>(resolve => { release = resolve; });
    return release;
  }

  hint(): void {
    for (const stream of this.#fake.streams) if (!stream.closed) stream.send('notice', {});
  }

  readonly #answer = async ({ json }: Call) => {
    for (const lease of json.acknowledge ?? []) {
      const delivery = this.leased.get(lease);
      if (delivery && this.leased.delete(lease)) this.acknowledged.push(delivery.deliveryId);
    }
    for (const lease of json.release ?? []) {
      const delivery = this.leased.get(lease);
      if (delivery && this.leased.delete(lease)) {
        this.released.push(delivery.deliveryId);
        this.#pending.push(delivery);
      }
    }
    const subscriptions: Subscription[] = json.subscriptions ?? [];
    if (subscriptions.length) this.claims++;
    const notifications = [];
    for (const item of [...this.#pending]) {
      if (!subscriptions.some(s => s.type === item.type && s.scope === item.scope && s.key === item.key)) continue;
      const lease = randomUUID();
      this.#pending.splice(this.#pending.indexOf(item), 1);
      this.leased.set(lease, item);
      notifications.push({ ...item, lease });
      if (notifications.length === 8) break;
    }
    if (notifications.length) await this.#held;
    return { json: { notifications, leaseSeconds: 30 } };
  };
}

export async function listen(page: Page, types = ['review']) {
  await page.evaluate(notifications => {
    portaqor.follow({ notifications }, {
      onReady: () => log.push('ready'),
      onMessage: message => { log.push(message.deliveryId ?? String(message.data)); },
    });
  }, types);
  await expect.poll(() => readLog(page)).toContain('ready');
}
