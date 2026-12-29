import type { PortaqorClient } from './client.ts';
import { codeOf, invalid, isPassing, PortaqorError, report } from './errors.ts';
import { observe } from './live.ts';
import { hasPage } from './page.ts';
import { orAborted, sleep, times } from './time.ts';
import type { Conversation, ConversationOptions, Scope } from './types.ts';

type Snapshot<T> = Pick<Conversation<T>, 'entries' | 'unread' | 'me' | 'viewers' | 'private'> & { id: string | null; revision?: string | null; unchanged?: boolean };

function sameViewers(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((viewer, i) => viewer === b[i]);
}

function sameGroups(a: readonly (readonly string[])[], b: readonly (readonly string[])[]): boolean {
  return a.length === b.length && a.every((group, i) => sameViewers(group, b[i]!));
}

/** @internal A handle belongs to its view. Opening a handle never creates server state. */
export function conversation<T>(
  client: PortaqorClient, scope: Scope | undefined, audience: 'all' | readonly string[],
  changed: ((chat: Conversation<T>) => void) | undefined, onError: ((error: unknown) => void) | undefined,
  parent: AbortSignal, opened: Promise<void>, suspended: () => boolean, options?: ConversationOptions,
): Conversation<T> {
  parent.throwIfAborted();
  if (!scope) throw invalid('Follow one scope for a conversation.');
  if (audience !== 'all' && (!Array.isArray(audience) || !audience.length)) throw invalid('Choose the viewers.');
  const interval = options?.pollInterval;
  if (interval !== undefined && interval !== 0 && (!Number.isInteger(interval) || interval < 1000 || interval > 3600000))
    throw invalid('Use 0 for manual reads or 1000 to 3600000 milliseconds.');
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

  async function ask(action: string, fields?: object, automatic = false): Promise<void> {
    let next: Snapshot<T>;
    try {
      next = await client.conversation({ ...address, action, ...fields }, signal, automatic) as Snapshot<T>;
      signal.throwIfAborted();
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
    } catch (error) {
      // A rolling upgrade can route this read to an older host that rejects unknown fields.
      if (action === 'read' && fields && codeOf(error) === 'invalid' && !signal.aborted) return ask('read', undefined, automatic);
      if (['denied', 'conflict', 'sign_in'].includes(codeOf(error) ?? '')) current = undefined;
      throw error;
    }
    // Entries are immutable. Compare sequence numbers instead of serializing all the message text on every read.
    const tell = changed && (!current || current.me !== next.me || current.id !== next.id || current.unread !== next.unread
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

  async function watch(): Promise<void> {
    while (!signal.aborted) {
      if (!suspended() && (!hasPage() || document.visibilityState === 'visible')) {
        try { await read(true); }
        catch (error) {
          if (signal.aborted) return;
          if (codeOf(error) !== 'idle') observe((onError ?? report)(error));
          if (!isPassing(error) && !['idle', 'conflict'].includes(codeOf(error) ?? '')) return;
        }
      }
      await sleep(interval ?? times.poll, signal);
    }
  }
  if (changed && interval !== 0) void watch().catch(error => { if (!signal.aborted) report(error); });
  return chat;
}
