import type { PortaqorClient } from './client.ts';
import { conversation, unread } from './conversation.ts';
import { invalid, isPassing, PortaqorError, report } from './errors.ts';
import { observe } from './live.ts';
import { original, type Callbacks } from './notifications.ts';
import { pause } from './pace.ts';
import { hasPage } from './page.ts';
import { checkAbort, createController, orAborted, sleepUntil } from './time.ts';
import type { Change, Following, MountOptions, Topics, View } from './types.ts';

interface Turn {
  value: unknown;
  work: (value: any, signal: AbortSignal) => Promise<unknown>;
  result: Promise<unknown>;
}

/** @internal A page, dialog or component owns its reads and actions, but shares the client's connections and token. */
export function mount<T>(client: PortaqorClient, topics: Topics, options: MountOptions<T>): View {
  const { signal: parent, read, onData, onError, messageKey, messageKeyLimit = 256,
    shouldRead, retryRead, minInterval, restore = true, ...handlers } = options;
  if (typeof restore !== 'boolean' || !Number.isSafeInteger(messageKeyLimit) || messageKeyLimit < 1) throw invalid('Invalid view options.');
  const controller = createController();
  const { signal } = controller;
  const actions = new Map<string, Promise<unknown>>();
  /** For `latest`: the newest call of each name, and the one that has not started yet. */
  const running = new Map<string, Promise<unknown>>();
  const turns = new Map<string, Turn>();
  const seen = new Set<string>();
  const scope = topics.scopes?.length === 1 ? { ...topics.scopes[0]! } : undefined;
  let start!: () => void;
  const opened = new Promise<void>(resolve => { start = resolve; });
  let subscription: Following;
  let ready = false, reading = false, dirty = false;
  let suspended = false;
  let snapshot: AbortController | undefined;
  /** When the next read may start, on the steady clock, and what ends the wait for it early. */
  let nextRead = 0;
  let waiting: AbortController | undefined;
  let failures = 0, changes = 0;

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
        snapshot ??= createController();
        const request = snapshot.signal;
        try {
          if (performance.now() < nextRead) {
            waiting = createController();
            await sleepUntil(nextRead, AbortSignal.any([request, waiting.signal])).catch(() => checkAbort(request));
          }
          // Whatever has changed until now is part of this read.
          dirty = false;
          const interval = (typeof minInterval === 'function' ? minInterval(changes) : minInterval ?? 0) * 1000;
          changes = 0;
          nextRead = performance.now() + interval;
          const value = await orAborted(read(request), request);
          publish(value, request, followUp);
        } catch (error) {
          if (!request.aborted) readFailed(error);
        }
        followUp = !request.aborted;
      }
    } finally {
      reading = false;
    }
  }

  function publish(value: T, request: AbortSignal, followUp: boolean): void {
    failures = 0;
    // An overtaken answer is still the newest one for a while when the next read has to wait.
    const last = !dirty || followUp || nextRead > performance.now();
    if (onData && last && !request.aborted) observe(onData(value), onError, request);
  }

  function readFailed(failure: unknown): void {
    // A refusal stays one, so only failures that pass by themselves are worth another read.
    if (retryRead && isPassing(failure)) {
      dirty = true;
      const delay = Math.max((failure.retryAfter ?? 0) * 1000, pause(++failures));
      nextRead = Math.max(nextRead, performance.now() + delay);
    }
    try { observe((onError ?? report)(failure)); }
    catch (error) { report(error); }
  }

  /** Only an explicit request by the page skips the wait. */
  function refresh(): void {
    nextRead = 0;
    waiting?.abort();
    schedule();
  }

  function schedule(): void {
    if (!ready || suspended || !read || signal.aborted) return;
    dirty = true;
    if (!reading) {
      // A single reply can carry a reset and several changes. Read once after processing all of them.
      reading = true;
      queueMicrotask(() => { void load().catch(report); });
    }
  }

  function latest<V, R>(name: string, value: V, work: (value: V, signal: AbortSignal) => Promise<R>): Promise<R> {
    if (signal.aborted) return Promise.reject(signal.reason);
    const next = turns.get(name);
    if (next) {
      Object.assign(next, { value, work });
      return next.result as Promise<R>;
    }
    const turn = { value, work } as Turn;
    const previous = running.get(name);
    if (previous) turns.set(name, turn);
    const action = Promise.resolve(previous).catch(() => undefined).then(() => {
      if (previous) turns.delete(name);
      checkAbort(signal);
      return turn.work(turn.value, signal);
    });
    const result = orAborted(action, signal).finally(() => {
      if (running.get(name) === result) running.delete(name);
    });
    running.set(name, result);
    turn.result = result;
    return result as Promise<R>;
  }

  function once<R>(name: string, work: (signal: AbortSignal) => Promise<R>): Promise<R> {
    if (signal.aborted) return Promise.reject(signal.reason);
    const pending = actions.get(name);
    if (pending) return pending as Promise<R>;
    // Reserve the name before entering application code, including a synchronous second submit.
    const action = Promise.resolve().then(() => {
      checkAbort(signal);
      return work(signal);
    });
    const result = orAborted(action, signal).finally(() => actions.delete(name));
    actions.set(name, result);
    return result;
  }

  function changeHandler<C extends Change>(event: 'changed' | 'presence' | 'state', handler?: (change: C) => void) {
    return (change: C) => {
      if (!ready || suspended) return;
      if (read && (shouldRead?.(change, event) ?? true)) {
        changes++;
        schedule();
      }
      if (!signal.aborted) return handler?.call(handlers, change);
    };
  }

  checkAbort(parent);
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
      start();
      suspended = false;
      schedule();
      if (!signal.aborted) return handlers.onReady?.();
    },
    onChanged: changeHandler('changed', handlers.onChanged),
    onState: changeHandler('state', handlers.onState),
    // Following with this handler makes the page come back sooner after a lost connection.
    ...((handlers.onPresence || read) && { onPresence: changeHandler('presence', handlers.onPresence) }),
    onReset() {
      suspended = false;
      schedule();
      if (!signal.aborted) return handlers.onReset?.();
    },
    onMessage(message) {
      if (!ready) return;
      const key = messageKey?.(message);
      if (signal.aborted) return;
      if (typeof key === 'string') {
        if (seen.has(key)) return;
        if (seen.size >= messageKeyLimit) seen.delete(seen.values().next().value!);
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
  if (hasPage()) addEventListener('pagehide', event => { if (!event.persisted || !restore) close(); }, { signal });
  const chat = { client, scope, onError, parent: signal, opened, suspended: () => suspended };
  return {
    signal, refresh, once, latest, close, setPresence: value => subscription.setPresence(value),
    unread: (changed, options) => unread(chat, changed, options),
    conversation: (audience, changed, options) => conversation(chat, audience, changed, options),
  };
}
