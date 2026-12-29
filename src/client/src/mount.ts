import type { Client } from './client.ts';
import { PortaqorError, report } from './errors.ts';
import { observe } from './live.ts';
import { original, type Callbacks } from './notifications.ts';
import { hasPage } from './page.ts';
import { orAborted } from './time.ts';
import type { Change, MountOptions, StateChange, Subscription, Topics, View } from './types.ts';

/** A page, dialog or component owns its reads and actions, but shares the client's connections and token. */
export function mount<T>(client: Client, topics: Topics, options: MountOptions<T>): View {
  const { signal: parent, read, onData, onError, messageKey, shouldRead, pace, ...handlers } = options;
  const controller = new AbortController();
  const { signal } = controller;
  const actions = new Map<string, Promise<unknown>>();
  const seen = new Set<string>();
  let subscription: Subscription;
  let ready = false, reading = false, dirty = false;
  let suspended = false;
  let snapshot: AbortController | undefined;

  function stop(reason?: unknown): void {
    if (signal.aborted) return;
    subscription.close();
    controller.abort(reason);
    snapshot?.abort(reason);
    actions.clear();
    seen.clear();
  }

  // Skip the first overtaken answer in a burst. If writes keep coming, publish the
  // serial follow-up reads in order so the screen can catch up while they continue.
  async function load(): Promise<void> {
    if (!read) return;
    let followUp = false;
    try {
      while (dirty && !suspended && !signal.aborted) {
        const request = (snapshot ??= new AbortController()).signal;
        try {
          if (pace) await orAborted(pace.turn(request), request);
          dirty = false;
          const value = await orAborted(read(request), request);
          if (onData && (!dirty || followUp) && !request.aborted) observe(onData(value), onError, request);
        } catch (error) {
          if (!request.aborted) {
            dirty = !!pace?.failed(error) || dirty;
            try { observe((onError ?? report)(error)); }
            catch (failure) { report(failure); }
          }
        }
        followUp = !request.aborted;
      }
    } finally {
      reading = false;
    }
  }

  function refresh(): void {
    if (!ready || suspended || !read || signal.aborted) return;
    dirty = true;
    if (!reading) {
      // A single reply can carry a reset and several changes. Read once after processing all of them.
      reading = true;
      queueMicrotask(() => { void load().catch(report); });
    }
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
  const callbacks: Callbacks = {
    ...handlers,
    [original]: handlers.onMessage,
    onMode(mode, error) {
      if (mode === 'paused') {
        // A read made before sleep can return after the session changed. Keep actions and their keys intact.
        suspended = true;
        dirty = false;
        snapshot?.abort();
        snapshot = undefined;
      }
      if (!signal.aborted) return handlers.onMode?.(mode, error);
    },
    onReady() {
      ready = true;
      suspended = false;
      refresh();
      if (!signal.aborted) return handlers.onReady?.();
    },
    onChanged(change) {
      if (!ready || suspended) return;
      if (shouldRead?.(change) ?? true) refresh();
      if (!signal.aborted) return handlers.onChanged?.(change);
    },
    onState(change: StateChange) {
      if (!ready || suspended) return;
      if (shouldRead?.(change)) refresh();
      if (!signal.aborted) return handlers.onState?.(change);
    },
    // Following with this handler makes the page come back sooner after a lost connection.
    ...(handlers.onPresence && { onPresence(change: Change) { if (ready && !suspended) return handlers.onPresence?.(change); } }),
    onReset() {
      suspended = false;
      refresh();
      if (!signal.aborted) return handlers.onReset?.();
    },
    onMessage(message) {
      if (!ready) return;
      const key = messageKey?.(message);
      if (signal.aborted) return;
      if (typeof key === 'string') {
        if (seen.has(key)) return;
        if (seen.size >= 256) seen.delete(seen.values().next().value!);
        seen.add(key);
      }
      return handlers.onMessage?.(message);
    },
    onRefused(refused) {
      // The view's read can depend on all its topics. A partial subscription cannot keep it current.
      const error = new PortaqorError('denied', 'Topic refused.', { status: 403 });
      stop(error);
      if (handlers.onRefused) return handlers.onRefused(refused);
      return (onError ?? report)(error);
    },
    onEnd(error) {
      stop(error);
      if (handlers.onEnd) return handlers.onEnd(error);
      if (error.code !== 'closed') return (onError ?? report)(error);
    },
  };
  if (typeof handlers.onMessage !== 'function') delete callbacks.onMessage;
  subscription = client.follow(topics, callbacks);
  const close = () => stop();
  parent?.addEventListener('abort', () => stop(parent.reason), { signal, once: true });
  if (hasPage()) addEventListener('pagehide', event => { if (!event.persisted) close(); }, { signal });
  return { signal, refresh, once, close };
}
