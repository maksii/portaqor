import type { PortaqorClient } from './client.ts';
import { codeOf, invalid, isPassing, PortaqorError, report } from './errors.ts';
import { observe } from './live.ts';
import { hasPage } from './page.ts';
import { orAborted, sleep, times } from './time.ts';
import type { Conversation, Scope } from './types.ts';

type Snapshot<T> = Pick<Conversation<T>, 'entries' | 'unread' | 'me' | 'viewers' | 'private'> & { id: string | null };

/** @internal A handle belongs to its view. Opening a handle never creates server state. */
export function conversation<T>(
  client: PortaqorClient, scope: Scope | undefined, audience: 'all' | readonly string[],
  changed: ((chat: Conversation<T>) => void) | undefined, onError: ((error: unknown) => void) | undefined,
  parent: AbortSignal, opened: Promise<void>, suspended: () => boolean,
): Conversation<T> {
  parent.throwIfAborted();
  if (!scope) throw invalid('Follow one scope for a conversation.');
  if (audience !== 'all' && (!Array.isArray(audience) || !audience.length)) throw invalid('Choose the viewers.');
  const address = { scope: scope.name, key: scope.key, viewers: audience === 'all' ? undefined : [...audience] };
  const controller = new AbortController();
  const signal = AbortSignal.any([parent, controller.signal]);
  let current: Snapshot<T> | undefined;
  let tail = opened;
  let sending: { id: string | null } | undefined;
  signal.addEventListener('abort', () => { current = undefined; }, { once: true });

  // One snapshot at a time, including replies to writes. A slow read can never undo a later end or mark.
  function run(work: () => Promise<void>): Promise<void> {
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
      if (typeof next.me !== 'string' || (next.id !== null && typeof next.id !== 'string') || (action === 'open' && !next.id)
        || !Array.isArray(next.entries) || !Array.isArray(next.viewers) || !Array.isArray(next.private) || !Number.isSafeInteger(next.unread)) {
        throw new PortaqorError('failed', 'Invalid conversation.');
      }
    } catch (error) {
      if (['denied', 'conflict', 'sign_in'].includes(codeOf(error) ?? '')) current = undefined;
      throw error;
    }
    // Entries are immutable. Compare sequence numbers instead of serializing all the message text on every read.
    const tell = changed && (!current || current.id !== next.id || current.unread !== next.unread
      || current.entries.at(-1)?.sequence !== next.entries.at(-1)?.sequence || current.entries.length !== next.entries.length
      || JSON.stringify(current.viewers) !== JSON.stringify(next.viewers) || JSON.stringify(current.private) !== JSON.stringify(next.private));
    current = next;
    if (tell) {
      try { observe(changed(chat), onError, signal); }
      catch (error) { report(error); }
    }
  }

  const chat: Conversation<T> = {
    get me() { return current?.me; },
    get viewers() { return current?.viewers ?? []; },
    get private() { return current?.private ?? []; },
    get entries() { return current?.entries ?? []; },
    get unread() { return current?.unread ?? 0; },
    read: () => run(() => ask('read')),
    send(data, request = crypto.randomUUID()) {
      const target = { id: current?.id ?? null };
      sending = target;
      return run(async () => {
        if (!target.id && !current?.id) await ask('open');
        signal.throwIfAborted();
        target.id ??= current!.id;
        await ask('send', { id: target.id, request, data });
      }).finally(() => { if (sending === target) sending = undefined; });
    },
    markRead() {
      const id = current?.id, through = current?.entries.at(-1)?.sequence;
      return run(async () => { if (id && through) await ask('mark', { id, through }); });
    },
    end() {
      // Pin the room seen at the click, or the one a queued send is about to open. Never retarget a
      // delayed end to a replacement that an intervening refresh happened to find.
      const target = sending ?? (current && { id: current.id });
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
        try { await run(() => ask('read', undefined, true)); }
        catch (error) {
          if (signal.aborted) return;
          if (codeOf(error) !== 'idle') observe((onError ?? report)(error));
          if (!isPassing(error) && !['idle', 'conflict'].includes(codeOf(error) ?? '')) return;
        }
      }
      await sleep(times.poll, signal);
    }
  }
  if (changed) void watch().catch(error => { if (!signal.aborted) report(error); });
  return chat;
}
