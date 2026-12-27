import { PortaqorError } from './errors.ts';
import { isJobKey, jobId, type Job } from './job.ts';
import { sessionKey } from './tabs.ts';
import type { ClientOptions } from './types.ts';

/** Only the handle belongs in the tab, never the token, input, result or progress. */
type Handle = { id: string; key?: string };

// Clients in one document can share a tab store. Keep only the pending turns in memory, never the keys of visitor jobs.
const pending = new WeakMap<object, Map<string, symbol>>();

/** A client keeps its own handles unless the page explicitly supplies tab storage. */
export class SavedJobs {
  readonly #name: string;
  readonly #visitor: boolean;
  readonly #onError: ClientOptions['onStorageError'];
  readonly #starting = new Map<string, () => boolean>();
  readonly #storage: ClientOptions['jobStorage'];
  readonly #jobs = new Map<string, Handle>();
  #blocked = false;
  owner: string | undefined;

  constructor(base: string, options: ClientOptions) {
    this.#name = sessionKey('portaqor.jobs', base, options);
    this.#visitor = options.clientId === undefined;
    this.#storage = options.jobStorage;
    this.#onError = options.onStorageError;
  }

  /** Only the latest start may replace the slot, even if an earlier answer arrives last. */
  starting(name: string): (job?: Job) => void {
    if (typeof name !== 'string') throw new PortaqorError('invalid', 'A saved job needs a name.');
    this.#starting.get(name)?.();
    const turn = Symbol();
    const slot = JSON.stringify([this.#name, name]);
    const shared = this.#shared();
    // A new user may replace the previous owner's slots. An older response must not reverse that switch.
    const previous = this.#visitor ? undefined : this.#load();
    shared?.set(slot, turn);
    const release = () => {
      if (this.#starting.get(name) !== release) return false;
      this.#starting.delete(name);
      if (shared && shared.get(slot) !== turn) return false;
      shared?.delete(slot);
      return true;
    };
    this.#starting.set(name, release);
    return job => {
      if (!release() || !job) return;
      const other = this.#load();
      if (other !== undefined && other !== previous) return;
      const replaces = this.#jobs.has(name);
      this.#jobs.set(name, job.key === undefined ? { id: job.id } : { id: job.id, key: job.key });
      job.rememberedAs(name);
      this.#save(replaces);
    };
  }

  get(name: string): Handle | undefined {
    this.#load();
    return this.#jobs.get(name);
  }

  forget(name: string, job?: Job): void {
    if (!job) {
      this.#starting.get(name)?.();
      this.#shared()?.delete(JSON.stringify([this.#name, name]));
    }
    const handle = this.get(name);
    if (!handle || (job && (job.id !== handle.id || job.key !== handle.key))) return;
    this.#jobs.delete(name);
    this.#save();
  }

  clear(signedOut: boolean): void {
    for (const release of this.#starting.values()) release();
    this.#jobs.clear();
    if (signedOut && this.#storage) {
      try {
        const storage = this.#storage();
        const text = storage.getItem(this.#name);
        // A delayed sign-out in an old client may arrive after the next user saved a job.
        if (this.owner !== undefined && text && JSON.parse(text).owner !== this.owner) return;
        storage.removeItem(this.#name);
      } catch {
        // If ownership cannot be checked, never erase a later user's data.
        this.#unavailable();
      }
    }
  }

  #shared(): Map<string, symbol> | undefined {
    if (!this.#storage || this.#blocked) return;
    try {
      // A store may have several accessors, or one accessor may wrap it afresh on each call.
      const store = this.#storage();
      const slots = pending.get(store) ?? pending.get(this.#storage) ?? new Map<string, symbol>();
      pending.set(store, slots);
      pending.set(this.#storage, slots);
      return slots;
    } catch {
      this.#unavailable();
      return undefined;
    }
  }

  /** Reloads just this user's jobs. Returns the other owner's ID if the store has changed hands. */
  #load(): string | undefined {
    if (!this.#storage || this.#blocked) return;
    let text: string | null;
    try {
      text = this.#storage().getItem(this.#name);
    } catch {
      this.#unavailable();
      return;
    }
    this.#jobs.clear();
    if (text === null) return;
    let invalid = false;
    try {
      const { owner, jobs } = JSON.parse(text);
      if (this.#visitor ? owner !== undefined : typeof owner !== 'string') throw new Error();
      if (owner !== this.owner) return owner;
      if (!Array.isArray(jobs)) throw new Error();
      for (const entry of jobs) {
        if (!Array.isArray(entry) || entry.length !== 2 || typeof entry[0] !== 'string') {
          invalid = true;
          continue;
        }
        const [name, handle] = entry;
        const { id, key } = handle ?? {};
        if (typeof id !== 'string' || !jobId.test(id) || (this.#visitor ? !isJobKey(key) : key !== undefined)) {
          invalid = true;
          continue;
        }
        this.#jobs.set(name, key === undefined ? { id: id.toLowerCase() } : { id: id.toLowerCase(), key });
      }
    } catch {
      invalid = true;
    }
    if (invalid) {
      this.#save();
      this.#warn('invalid');
    }
    return undefined;
  }

  #save(obsolete = true): void {
    if (!this.#storage || this.#blocked) return;
    try {
      if (this.#jobs.size) this.#storage().setItem(this.#name, JSON.stringify({ owner: this.owner, jobs: [...this.#jobs] }));
      else this.#storage().removeItem(this.#name);
    } catch {
      // If adding a new slot failed, the other handles are still usable after reload.
      if (obsolete) {
        try { this.#storage().removeItem(this.#name); } catch { /* Storage is blocked. */ }
      }
      this.#unavailable();
    }
  }

  #unavailable(): void {
    if (this.#blocked) return;
    this.#blocked = true;
    this.#warn('unavailable');
  }

  #warn(code: 'invalid' | 'unavailable'): void {
    try { this.#onError?.(new PortaqorError(code, 'The saved jobs in this tab could not be used.')); }
    catch (error) { reportError(error); }
  }
}
