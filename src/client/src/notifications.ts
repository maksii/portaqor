import { PortaqorError, report } from './errors.ts';
import { hasPage } from './page.ts';
import type { Pace } from './pace.ts';
import { now, orAborted, since, times } from './time.ts';
import { encodeInput, readRecord, type Transport } from './transport.ts';
import type { FollowHandlers, Message, Scope } from './types.ts';

type Handler = NonNullable<FollowHandlers['onMessage']>;
type Tasks = Map<Handler, Promise<boolean>>;
/** Keep the identity of a mounted callback outside its per-view replay filter. */
export const original = Symbol();
export interface Callbacks extends FollowHandlers {
  [original]?: Handler | undefined;
}

type Filter = { type: string; scope?: string; key?: string };
type Delivery = Message & { deliveryId: string; lease: string };
type Settlement = { action: 'acknowledge' | 'release' | 'renew'; due: number; expired: () => boolean };
type View = { types: readonly string[]; scopes: () => readonly Scope[]; handlers: Callbacks; signal: AbortSignal };

/** A single queue for this client's signed-in views. A notice on the stream is only a hint to check the inbox. */
export class Notifications {
  readonly #transport: Transport;
  readonly #pace: Pace;
  readonly #closed = new AbortController();
  readonly #views = new Set<View>();
  readonly #leases = new Map<string, Settlement>();
  readonly #running = new Map<string, { lease: string; tasks: Tasks }>();
  readonly #seen = new WeakMap<Handler, Set<string>>();
  #request: AbortController | undefined;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #offline = hasPage() && navigator.onLine === false;
  #paused = false;
  #next = 0;
  #remaining: string[] = [];

  constructor(transport: Transport, pace: Pace) {
    this.#transport = transport;
    this.#pace = pace;
    if (!hasPage()) return;
    const options = { signal: this.#closed.signal };
    const check = () => {
      this.#next = 0;
      this.#schedule();
    };
    addEventListener('focus', check, options);
    addEventListener('blur', () => this.#schedule(), options);
    document.addEventListener('visibilitychange', check, options);
    addEventListener('online', () => { this.#offline = false; check(); }, options);
    addEventListener('offline', () => { this.#offline = true; this.#stop(); }, options);
  }

  subscribe(types: readonly string[], scopes: View['scopes'], handlers: FollowHandlers, signal: AbortSignal): void {
    const view = { types, scopes, handlers, signal };
    this.#views.add(view);
    signal.addEventListener('abort', () => {
      this.#views.delete(view);
      if (!this.#views.size) this.#remaining = [];
      this.#schedule();
    }, { once: true });
    this.notify();
  }

  notify(): void {
    this.#paused = false;
    this.#next = 0;
    this.#schedule();
  }

  pause(): void {
    this.#paused = true;
    this.#stop();
  }

  close(): void {
    this.#closed.abort();
    this.pause();
  }

  #stop(): void {
    clearTimeout(this.#timer);
    this.#request?.abort();
  }

  #eligible(): boolean {
    return !!this.#views.size && (!hasPage() || (document.visibilityState === 'visible' && document.hasFocus?.() !== false));
  }

  // A slow handler must not delay renewals. Keep settlements queued until a response confirms them.
  #schedule(): void {
    clearTimeout(this.#timer);
    if (this.#request || this.#paused || this.#offline || this.#closed.signal.aborted) return;
    const active = this.#eligible();
    // Leave room for eight more items in the next reply. Settlements still run at capacity.
    let due = active && this.#running.size <= 24 ? this.#next : Infinity;
    for (const value of this.#leases.values()) {
      if (active || value.action !== 'renew') due = Math.min(due, value.due);
    }
    if (due < Infinity) this.#timer = setTimeout(() => void this.#run(), Math.max(0, Math.ceil(due - performance.now())));
  }

  #filters(): Map<string, Filter> {
    const unique = new Map<string, Filter>();
    for (const { types, scopes } of this.#views) {
      const current = scopes();
      for (const type of types) {
        unique.set(type, { type });
        for (const { name, key } of current) unique.set(type + ' ' + name + ' ' + key, { type, scope: name, key });
      }
    }
    return unique;
  }

  async #run(): Promise<void> {
    const { signal } = this.#request = new AbortController();
    try {
      let filters: string[] = [];
      do {
        await this.#pace.turn('notifications', signal);
        signal.throwIfAborted();
        const active = this.#eligible();
        const started = now();
        // A page or scope can disappear while another batch is in flight.
        const current = active && this.#running.size <= 24 && (filters.length || this.#next <= started.steady)
          ? this.#filters() : undefined;
        if (current && !filters.length) {
          this.#next = started.steady + 30_000;
          // Resume where capacity ran out before returning to the first busy widget.
          filters = [...new Set([...this.#remaining, ...current.keys()])];
          this.#remaining = [];
        }
        filters = filters.filter(key => current?.has(key));
        const batch = filters.splice(0, 50);
        const subscriptions = batch.map(key => current!.get(key));
        for (const [lease, value] of this.#leases) {
          if (value.expired()) this.#leases.delete(lease);
        }
        // The server settles first. Keep failed items leased while draining older pages, or the
        // next claim would pick up the same failures again and starve the rest of the inbox.
        const pending = [...this.#leases].filter(([, { action, due }]) => due <= started.steady &&
          (active || action !== 'renew') && (!subscriptions.length || action !== 'release')).slice(0, 50);
        if (!subscriptions.length && !pending.length) break;
        const changes: Partial<Record<Settlement['action'], string[]>> = {};
        for (const [lease, { action }] of pending) (changes[action] ??= []).push(lease);
        const json = encodeInput(subscriptions.length ? { ...changes, subscriptions } : changes);
        const response = await this.#transport.send({ path: '/notifications', json },
          AbortSignal.any([signal, AbortSignal.timeout(15_000)]), () => {
            // A token renewal or 401 retry may outlive the view or its turn in the foreground.
            if (batch.length || changes.renew) {
              const fresh = this.#eligible() && this.#filters();
              if (!fresh || batch.some(key => !fresh.has(key)) ||
                  changes.renew?.some(lease => this.#leases.get(lease)?.action !== 'renew')) {
                if (batch.length) this.#next = 0;
                this.#request?.abort();
                signal.throwIfAborted();
              }
            }
          });
        const answer = await readRecord(response);
        signal.throwIfAborted();
        const items = answer['notifications'] as Delivery[];
        const duration = Number(answer['leaseSeconds']) * 1000;
        if (!Array.isArray(items) || !(duration >= 1000)) throw new PortaqorError('failed');
        // Browsers can freeze their timers while a claim is in flight.
        const expired = () => since(started) >= duration;
        if (expired()) {
          this.#next = 0;
          break;
        }
        const renew = started.steady + duration / 3;
        for (const [lease, value] of pending) {
          if (value.action === 'renew') {
            value.due = renew;
            value.expired = expired;
          } else this.#leases.delete(lease);
        }
        for (const item of items) this.#accept(item, { action: 'renew', due: renew, expired });
        if (items.length === 8) filters.push(...batch);
        if (filters.length && this.#running.size > 24) {
          this.#remaining = filters;
          this.#next = 0;
          break;
        }
      } while (filters.length);
    } catch (error) {
      if (!signal.aborted) {
        this.#next = 0;
        this.#pace.defer('notifications', (error instanceof PortaqorError && error.retryAfter) || times.poll / 1000);
      }
    } finally {
      this.#request = undefined;
      this.#schedule();
    }
  }

  #accept(item: Delivery, value: Settlement): void {
    const { lease, ...message } = item;
    const id = message.deliveryId;
    // The same delivery can get another lease if the tab slept during a callback. Only settle the current one.
    const previous = this.#running.get(id);
    if (previous) this.#leases.delete(previous.lease);
    const tasks = previous?.tasks ?? new Map();
    this.#running.set(id, { lease, tasks });
    this.#leases.set(lease, value);
    void this.#deliver(message, value.expired, tasks).then(success => {
      if (this.#running.get(id)?.lease !== lease) return;
      this.#running.delete(id);
      const pending = this.#leases.get(lease);
      if (!pending) return this.#schedule();
      this.#leases.set(lease, { ...pending, action: success ? 'acknowledge' : 'release', due: 0 });
      if (!success) this.#next = Math.min(this.#next, performance.now() + times.poll);
      this.#schedule();
    });
  }

  async #deliver(message: Message & { deliveryId: string }, expired: () => boolean, tasks: Tasks): Promise<boolean> {
    const { type, scope, key, deliveryId } = message;
    let complete = true;
    const owners = () => {
      const current = new Map<Handler, AbortSignal>();
      for (const view of [...this.#views]) {
        if (!view.types.includes(type)) continue;
        if (scope !== undefined && !view.scopes().some(item => item.name === scope && item.key === key)) continue;
        try {
          const handler = view.handlers[original] ?? view.handlers.onMessage;
          if (handler && !view.signal.aborted) current.set(handler, view.signal);
        } catch (error) {
          report(error);
          complete = false;
        }
      }
      return current;
    };

    const run = async (handler: Handler, signal: AbortSignal) => {
      let seen = this.#seen.get(handler);
      if (!seen) this.#seen.set(handler, seen = new Set());
      if (seen.has(deliveryId)) return true;
      // An earlier callback may have moved focus, hidden the page or closed this component.
      if (expired() || !this.#eligible() || this.#paused || this.#offline || (signal.aborted && !owners().has(handler))) return false;
      try {
        const result: unknown = handler(structuredClone(message));
        if (result) {
          // A replacement may have mounted during the work. Continue waiting on the same promise.
          const done = Promise.resolve(result);
          for (;;) {
            try {
              await orAborted(done, signal);
              break;
            } catch (error) {
              if (!signal.aborted) throw error;
              const next = owners().get(handler);
              if (!next) return false;
              signal = next;
            }
          }
        }
      } catch (error) {
        report(error);
        return false;
      }
      if (seen.size >= 256) seen.delete(seen.values().next().value!);
      seen.add(deliveryId);
      return true;
    };
    // On reclaim, include newly mounted handlers and share work still running for the old lease.
    const results = await Promise.all([...owners()].map(([handler, signal]) => {
      let task = tasks.get(handler);
      if (!task) {
        task = run(handler, signal).finally(() => tasks.delete(handler));
        tasks.set(handler, task);
      }
      return task;
    }));
    return complete && results.length > 0 && results.every(Boolean);
  }
}
