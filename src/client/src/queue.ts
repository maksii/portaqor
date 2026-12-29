import { codeOf, invalid, PortaqorError, report } from './errors.ts';
import { pause } from './pace.ts';
import { createController } from './time.ts';
import { isJobKey, newKey } from './transport.ts';
import type { ClientOptions, QueuedWrite, TabStore } from './types.ts';

/** A page can choose any string for a draft. Reserve a number for the queue. */
export const queueName = 0;

/** One write that waits. Its key stays the same after a reload, so the server does the work once however often it is sent. */
interface Entry extends QueuedWrite {
  key: string;
  /** Wall clock, because the next page has a steady clock of its own. */
  at: number;
  /** Milliseconds. */
  lasts: number;
  /** An attempt may have reached the server, so a later refusal does not mean that nothing was done. */
  sent?: true;
  /** A delay requested by the server, also for the next page. */
  after?: number;
}

/** Never generate a replacement key for a damaged write. The original may already have reached the server. */
function intact(entry: Entry): boolean {
  return !!entry && isJobKey(entry.key) && typeof entry.name === 'string' && entry.input !== undefined &&
    Number.isFinite(entry.at) && Number.isFinite(entry.lasts) && entry.lasts > 0 && entry.lasts <= 86_400_000;
}

/** What the queue needs from the client. */
export interface QueueHost {
  /** Sends one write with this key. */
  send(write: QueuedWrite, key: string, checkExpiry: () => void): Promise<unknown>;
  /** Waits. Rejects when the session or the client ends. */
  rest(milliseconds: number, signal: AbortSignal): Promise<void>;
  /** Nobody has looked at the page yet, or the browser has suspended it. */
  hidden(): boolean;
}

/** These say nothing about the write itself. After every other error, the same write would fail again. */
const passing = new Set(['network', 'unavailable', 'limited', 'in_progress', 'idle', 'configuration']);

/**
 * Writes that outlive their page. They are kept in the tab for the signed-in user and sent one after the other, by this page or by the next one.
 * Another user's client removes them unread, and a sign-out removes them too.
 */
export class Queue {
  readonly #host: QueueHost;
  readonly #store: TabStore<Entry[]>;
  readonly #onResult: ClientOptions['onQueueResult'];
  #running = false;
  /** Something has changed since the running delivery has looked. */
  #again = false;
  #wait = createController();
  /** The last write that waits for the user to be known. */
  #adding: Promise<void> | undefined;

  constructor(host: QueueHost, store: TabStore<Entry[]>, onResult: ClientOptions['onQueueResult']) {
    this.#host = host;
    this.#store = store;
    this.#onResult = onResult;
  }

  /** Resolves when the write is kept. Keeps it at once when the user is known already, so a page can leave after the call. */
  async add(name: string, input: unknown, expiresIn: number): Promise<void> {
    // The server keeps the keys for a day by default. A later attempt could do the work again.
    if (!Number.isFinite(expiresIn) || !(expiresIn > 0 && expiresIn <= 86_400)) throw invalid('Invalid expiresIn.');
    const entry: Entry = { name, input, key: newKey(), at: Date.now(), lasts: expiresIn * 1000 };
    const keep = () => this.#store.update(entries => Array.isArray(entries) ? [...entries, entry] : [entry]);
    if (this.#adding || !keep()) {
      // Before the user is known, the writes of one page wait in line, so that they keep their order.
      const turn = (this.#adding ?? Promise.resolve()).catch(() => undefined).then(async () => {
        await this.#store.get();
        if (!keep()) throw new PortaqorError('sign_in', 'Session ended.', { status: 401 });
      }).finally(() => { if (this.#adding === turn) this.#adding = undefined; });
      this.#adding = turn;
      await turn;
    }
    this.wake(true);
  }

  /** Sends what waits now, without the rest of a delay. A page that nobody has looked at starts nothing by itself. */
  wake(asked = false): void {
    this.#again = true;
    this.#wait.abort();
    if (this.#running || (!asked && this.#host.hidden())) return;
    this.#running = true;
    void this.#deliver().catch(error => {
      // The end of the session or of the client. The writes of a user who comes back wait for the next page.
      if (!codeOf(error)) report(error);
    }).finally(() => {
      this.#running = false;
      if (this.#again) this.wake(true);
    });
  }

  async #deliver(): Promise<void> {
    for (let failures = 0; ; ) {
      this.#wait = createController();
      this.#again = false;
      let entry: Entry | undefined;
      try {
        const entries = await this.#store.get();
        if (entries === undefined) return;
        entry = this.#first(entries);
        if (!entry) continue;
        const delay = Math.min((entry.after ?? 0) - Date.now(), remaining(entry));
        if (delay > 0) {
          await this.#rest(delay);
          continue;
        }
        await this.#send(entry);
        failures = 0;
      } catch (error) {
        if (!passing.has(codeOf(error) ?? '')) throw error;
        const told = ((error as PortaqorError).retryAfter ?? 0) * 1000;
        const left = remaining(entry);
        if (left > 0) await this.#rest(Math.min(left, Math.max(told, pause(++failures))));
      }
    }
  }

  /** Discard damaged writes, then reread the current queue before attempting delivery. */
  #first(entries: Entry[]): Entry | undefined {
    if (Array.isArray(entries) && entries.length && entries.every(intact)) return entries[0];
    this.#store.update(current => {
      const kept = Array.isArray(current) && current.filter(intact);
      return kept && kept.length ? kept : undefined;
    });
    return undefined;
  }

  async #send(entry: Entry): Promise<void> {
    // Check before every attempt, including a retry after the browser woke or renewed a token.
    const checkExpiry = () => {
      if (remaining(entry) <= 0) throw new PortaqorError('expired', 'Not delivered in time.');
    };
    let refused: PortaqorError | undefined;
    try {
      checkExpiry();
      this.#mark(entry, true);
      await this.#host.send({ name: entry.name, input: entry.input }, entry.key, checkExpiry);
    } catch (error) {
      const code = codeOf(error);
      const { message, ...details } = error as PortaqorError;
      const sent = entry.sent || details.outcome !== 'not_done' ? true : undefined;
      if (!sent || details.retryAfter) this.#mark(entry, sent, details.retryAfter);
      // The session has ended, and the storage was cleared if the user has left.
      if (code === undefined || code === 'closed' || code === 'sign_in' || code === 'other_user' || passing.has(code)) throw error;
      refused = entry.sent ? new PortaqorError(code, message, { ...details, outcome: 'unknown' }) : error as PortaqorError;
    }
    this.#settle(entry, refused);
  }

  async #rest(delay: number): Promise<void> {
    const { signal } = this.#wait;
    await this.#host.rest(delay, signal).catch(reason => {
      if (!signal.aborted) throw reason;
    });
  }

  #mark({ key }: Entry, sent: true | undefined, delay = 0): void {
    const after = delay > 0 ? Date.now() + delay * 1000 : undefined;
    this.#store.update(entries => entries?.map(entry => entry.key === key ? { ...entry, sent, after } as Entry : entry));
  }

  #settle(entry: Entry, refused?: PortaqorError): void {
    // Sent twice at the same time by two clients of a page, it was still done once. Only one of them reports it.
    let mine = false;
    this.#store.update(entries => {
      const others = entries?.filter(({ key }) => key !== entry.key);
      mine = others?.length !== entries?.length;
      return others?.length ? others : undefined;
    });
    if (!mine) return;
    try { this.#onResult?.({ name: entry.name, input: entry.input }, refused); }
    catch (error) { report(error); }
  }
}

function remaining(entry: Entry | undefined): number {
  return entry ? entry.lasts - Math.abs(Date.now() - entry.at) : Infinity;
}
