import type { PortaqorClient } from './client.ts';
import { codeOf, invalid, isPassing, PortaqorError, report } from './errors.ts';
import { observe } from './live.ts';
import { hasPage } from './page.ts';
import { orAborted, sleep, times } from './time.ts';
import type { Conversation, ConversationOptions, ConversationUnread, Scope } from './types.ts';

interface ChatView {
  client: PortaqorClient;
  scope: Scope | undefined;
  onError: ((error: unknown) => void) | undefined;
  parent: AbortSignal;
  opened: Promise<void>;
  suspended: () => boolean;
}

type Counts = Pick<ConversationUnread, 'all' | 'private'>;
type Snapshot<T> = Pick<Conversation<T>, 'entries' | 'unread' | 'me' | 'viewers' | 'private'> & { id: string | null; revision?: string | null; unchanged?: boolean };

function sameViewers(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((viewer, i) => viewer === b[i]);
}

function sameGroups(a: readonly (readonly string[])[], b: readonly (readonly string[])[]): boolean {
  return a.length === b.length && a.every((group, i) => sameViewers(group, b[i]!));
}

/** @internal A handle belongs to its view. Opening a handle never creates server state. */
export function conversation<T>(
  { client, scope, onError, parent, opened, suspended }: ChatView, audience: 'all' | readonly string[],
  changed: ((chat: Conversation<T>) => void) | undefined, options?: ConversationOptions,
): Conversation<T> {
  parent.throwIfAborted();
  if (!scope) throw invalid('Follow one scope for a conversation.');
  if (audience !== 'all' && (!Array.isArray(audience) || !audience.length)) throw invalid('Choose the viewers.');
  const interval = cadence(options);
  const address = { scope: scope.name, key: scope.key, viewers: audience === 'all' ? undefined : [...audience] };
  const controller = new AbortController();
  const signal = AbortSignal.any([parent, controller.signal]);
  let current: Snapshot<T> | undefined;
  let tail = opened;
  let reading: Promise<void> | undefined;
  let opening: { id: string | null } | undefined;
  signal.addEventListener('abort', () => { current = undefined; }, { once: true });

  // One snapshot at a time, including replies to writes. A slow read can never undo a later end or mark.
  function run(work: () => Promise<void>): Promise<void> {
    reading = undefined; // A write separates two reads, even while the first one is still waiting.
    const next = orAborted(tail, signal).then(() => {
      signal.throwIfAborted();
      if (suspended()) throw new PortaqorError('idle', 'The view is paused.');
      return work();
    });
    tail = next.catch(() => undefined);
    return next;
  }

  function checkSnapshot(action: string, next: Snapshot<T>): Snapshot<T> {
    if (next.unchanged) {
      if (action !== 'read' || !current?.revision || !current.id || current.id !== next.id
        || next.me !== current.me || next.revision !== current.revision) {
        current = undefined;
        throw new PortaqorError('failed', 'Invalid conversation revision.');
      }
      next = { ...next, entries: current.entries, unread: current.unread };
    }
    if (typeof next.me !== 'string' || (next.id !== null && typeof next.id !== 'string') || (action === 'open' && !next.id)
      || !Array.isArray(next.entries) || !Array.isArray(next.viewers) || !Array.isArray(next.private)
      || !next.private.every(Array.isArray) || !Number.isSafeInteger(next.unread)) {
      throw new PortaqorError('failed', 'Invalid conversation.');
    }
    return next;
  }

  async function ask(action: string, fields?: object, automatic = false): Promise<void> {
    let next: Snapshot<T>;
    try {
      next = await client.conversation({ ...address, action, ...fields }, signal, automatic) as Snapshot<T>;
      signal.throwIfAborted();
      next = checkSnapshot(action, next);
    } catch (error) {
      // A rolling upgrade can route this read to an older host that rejects unknown fields.
      if (action === 'read' && fields && codeOf(error) === 'invalid' && !signal.aborted) return ask('read', undefined, automatic);
      if (['denied', 'conflict', 'sign_in'].includes(codeOf(error) ?? '')) current = undefined;
      throw error;
    }
    // Entries are immutable. Compare sequence numbers instead of serializing all the message text on every read.
    const tell = changed && (current?.id !== next.id || current.me !== next.me || current.unread !== next.unread
      || current.entries.at(-1)?.sequence !== next.entries.at(-1)?.sequence || current.entries.length !== next.entries.length
      || !sameViewers(current.viewers, next.viewers) || !sameGroups(current.private, next.private));
    current = next;
    if (tell) {
      try { observe(changed(chat), onError, signal); }
      catch (error) { report(error); }
    }
  }

  function read(automatic = false): Promise<void> {
    if (reading) return reading;
    const pending = run(() => ask('read', current?.revision ? { revision: current.revision, seenAs: current.me } : undefined, automatic))
      .finally(() => { if (reading === pending) reading = undefined; });
    reading = pending;
    return pending;
  }

  function open(message?: { data: T; request: string }): Promise<void> {
    const target = { id: message ? current?.id ?? null : null };
    opening = target;
    return run(async () => {
      if (!message || (!target.id && !current?.id)) await ask('open');
      signal.throwIfAborted();
      target.id ??= current!.id;
      if (message) await ask('send', { id: target.id, ...message });
    }).finally(() => { if (opening === target) opening = undefined; });
  }

  const chat: Conversation<T> = {
    get me() { return current?.me; },
    get viewers() { return current?.viewers ?? []; },
    get private() { return current?.private ?? []; },
    get entries() { return current?.entries ?? []; },
    get unread() { return current?.unread ?? 0; },
    read: () => read(),
    join: () => open(),
    send: (data, request = crypto.randomUUID()) => open({ data, request }),
    markRead() {
      const id = current?.id, through = current?.entries.at(-1)?.sequence;
      return run(async () => { if (id && through) await ask('mark', { id, through }); });
    },
    end() {
      // Pin the room seen at the click, or the one a queued join or send is about to open. Never retarget a
      // delayed end to a replacement that an intervening refresh happened to find.
      const target = opening ?? (current && { id: current.id });
      return run(async () => {
        if (!target && !current) await ask('read');
        signal.throwIfAborted();
        const id = target ? target.id : current?.id;
        if (id) await ask('end', { id });
      });
    },
    close: () => controller.abort(),
  };

  if (changed) watchReads(read, signal, suspended, onError, interval);
  return chat;
}

function cadence(options: ConversationOptions | undefined): number {
  const interval = options?.pollInterval;
  if (interval !== undefined && interval !== 0 && (!Number.isInteger(interval) || interval < 1000 || interval > 3600000))
    throw invalid('Use 0 for manual reads or 1000 to 3600000 milliseconds.');
  return interval ?? times.poll;
}

function watchReads(read: (automatic: boolean) => Promise<void>, signal: AbortSignal, suspended: () => boolean,
  onError: ((error: unknown) => void) | undefined, interval: number): void {
  async function poll(): Promise<boolean> {
    try { await read(true); }
    catch (error) {
      if (signal.aborted) return false;
      const code = codeOf(error);
      if (code !== 'idle') observe((onError ?? report)(error));
      return isPassing(error) || code === 'idle' || code === 'conflict';
    }
    return true;
  }

  async function watch(): Promise<void> {
    while (!signal.aborted) {
      if (!suspended() && (!hasPage() || document.visibilityState === 'visible') && !await poll()) return;
      await sleep(interval, signal);
    }
  }
  if (interval !== 0) void watch().catch(error => { if (!signal.aborted) report(error); });
}

function checkCounts(next: Counts): void {
  const count = (value: number) => Number.isSafeInteger(value) && value >= 0;
  if (!count(next.all) || !Array.isArray(next.private) || !next.private.every(group =>
    count(group?.unread) && Array.isArray(group.viewers) && group.viewers.every((v: unknown) => typeof v === 'string'))) {
    throw new PortaqorError('failed', 'Invalid unread counts.');
  }
}

function countsChanged(current: Counts | undefined, next: Counts): boolean {
  return current?.all !== next.all || current.private.length !== next.private.length ||
    next.private.some((group, i) => group.unread !== current.private[i]!.unread || !sameViewers(group.viewers, current.private[i]!.viewers));
}

/** @internal One subscription covers a whole record, including collapsed panels. */
export function unread(
  { client, scope, onError, parent, opened, suspended }: ChatView,
  changed: ((summary: ConversationUnread) => void) | undefined, options?: ConversationOptions,
): ConversationUnread {
  parent.throwIfAborted();
  if (!scope) throw invalid('Follow one scope for a conversation.');
  const interval = cadence(options);
  const controller = new AbortController();
  const signal = AbortSignal.any([parent, controller.signal]);
  const address = { scope: scope.name, key: scope.key };
  let current: Counts | undefined;
  let pending: Promise<void> | undefined;
  signal.addEventListener('abort', () => { current = undefined; }, { once: true });

  async function ask(automatic: boolean): Promise<void> {
    await orAborted(opened, signal);
    signal.throwIfAborted();
    if (suspended()) throw new PortaqorError('idle', 'The view is paused.');
    try {
      const next = await client.conversation(address, signal, automatic, true) as Counts;
      signal.throwIfAborted();
      checkCounts(next);
      const tell = changed && countsChanged(current, next);
      current = next;
      if (tell) {
        try { observe(changed(summary), onError, signal); }
        catch (error) { report(error); }
      }
    } catch (error) {
      if (['denied', 'conflict', 'sign_in'].includes(codeOf(error) ?? '')) current = undefined;
      throw error;
    }
  }

  function read(automatic = false): Promise<void> {
    return pending ??= ask(automatic).finally(() => { pending = undefined; });
  }

  const summary: ConversationUnread = {
    get all() { return current?.all ?? 0; },
    get private() { return current?.private ?? []; },
    read: () => read(),
    close: () => controller.abort(),
  };
  if (changed) watchReads(read, signal, suspended, onError, interval);
  return summary;
}
