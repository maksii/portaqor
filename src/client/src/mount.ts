import type { Client } from './client.ts';
import { PortaqorError } from './errors.ts';
import { orAborted } from './time.ts';
import type { MountOptions, Subscription, Topics, View } from './types.ts';

/** A page, dialog or component owns its reads and actions, but shares the client's connections and token. */
export function mount<T>(client: Client, topics: Topics, options: MountOptions<T>): View {
  const { signal: parent, read, onData, onError, messageKey, ...handlers } = options;
  const controller = new AbortController();
  const { signal } = controller;
  const actions = new Map<string, Promise<unknown>>();
  const seen = new Set<string>();
  let subscription: Subscription;
  let ready = false, reading = false, dirty = false;

  function stop(reason?: unknown): void {
    if (signal.aborted) return;
    subscription.close();
    controller.abort(reason);
    actions.clear();
    seen.clear();
  }

  // Skip the first overtaken answer in a burst. If writes keep coming, publish the
  // serial follow-up reads in order so the screen can catch up while they continue.
  async function load(): Promise<void> {
    if (!read) return;
    reading = true;
    let followUp = false;
    try {
      while (dirty && !signal.aborted) {
        dirty = false;
        try {
          const value = await orAborted(read(signal), signal);
          if ((!dirty || followUp) && !signal.aborted) onData?.(value);
        } catch (error) {
          if (!signal.aborted) (onError ?? reportError)(error);
        }
        followUp = true;
      }
    } finally {
      reading = false;
    }
  }

  function refresh(): void {
    if (!ready || !read || signal.aborted) return;
    dirty = true;
    if (!reading) void load().catch(reportError);
  }

  function once<R>(name: string, work: (signal: AbortSignal) => Promise<R>): Promise<R> {
    if (signal.aborted) return Promise.reject(signal.reason);
    const pending = actions.get(name);
    if (pending) return pending as Promise<R>;
    // Reserve the name before entering application code, including a synchronous second submit.
    const action = Promise.resolve().then(() => {
      signal.throwIfAborted();
      return work(signal);
    });
    const result = orAborted(action, signal).finally(() => actions.delete(name));
    actions.set(name, result);
    return result;
  }

  parent?.throwIfAborted();
  subscription = client.follow(topics, {
    ...handlers,
    onReady() {
      ready = true;
      refresh();
      if (!signal.aborted) handlers.onReady?.();
    },
    onChanged(change) {
      if (!ready) return;
      refresh();
      if (!signal.aborted) handlers.onChanged?.(change);
    },
    onState(change) { if (ready) handlers.onState?.(change); },
    onReset() { refresh(); if (!signal.aborted) handlers.onReset?.(); },
    onMessage(message) {
      if (!ready) return;
      const key = messageKey?.(message);
      if (signal.aborted) return;
      if (typeof key === 'string') {
        if (seen.has(key)) return;
        if (seen.size >= 256) seen.delete(seen.values().next().value!);
        seen.add(key);
      }
      handlers.onMessage?.(message);
    },
    onRefused(refused) {
      // The view's read can depend on all its topics. A partial subscription cannot keep it current.
      const error = new PortaqorError('denied', 'A required topic was refused.', { status: 403 });
      stop(error);
      if (handlers.onRefused) handlers.onRefused(refused);
      else (onError ?? reportError)(error);
    },
    onEnd(error) {
      stop(error);
      if (handlers.onEnd) handlers.onEnd(error);
      else if (error.code !== 'closed') (onError ?? reportError)(error);
    },
  });
  const close = () => stop();
  parent?.addEventListener('abort', () => stop(parent.reason), { signal, once: true });
  addEventListener('pagehide', event => { if (!event.persisted) close(); }, { signal });
  return { signal, refresh, once, close };
}
