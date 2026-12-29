import { invalid, PortaqorError, report } from './errors.ts';
import { jobId, type Job } from './job.ts';
import { sessionKey } from './tabs.ts';
import { isJobKey } from './transport.ts';
import type { ClientOptions } from './types.ts';

/** A pending start can be looked up without repeating the work or storing its input or file. */
interface Start { type: string; key: string }
interface Handle { id?: string; key?: string; start?: Start }

// Clients in one document can share a tab store. Keep only the pending turns in memory, never the keys of visitor jobs.
interface Turn { explicit: Start | undefined }
const pending = new WeakMap<object, Map<string, Turn>>();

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

  /**
   * Only the latest start may replace the slot, even if an earlier answer arrives last.
   * Before dispatch, return a cleanup function for a definitive refusal of this start.
   * Finish the turn with a job or release it without an answer.
   */
  starting(name: string, explicit?: Start): (job?: Job, start?: Start) => (() => void) | undefined {
    if (typeof name !== 'string') throw invalid('Invalid job name.');
    const slot = JSON.stringify([this.#name, name]);
    const shared = this.#shared();
    // Signed-in requests can overlap before either gets a token and writes the pending start.
    const turn = { explicit: this.#visitor ? undefined : explicit };
    const sibling = explicit && sameStart(shared?.get(slot)?.explicit, explicit);
    this.#starting.get(name)?.();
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
    return (job, start) => {
      if (start) {
        if (this.#starting.get(name) !== release || (shared && shared.get(slot) !== turn)) return;
      } else if (!release() || !job) return;
      const other = this.#load();
      if (other !== undefined && other !== previous) return;
      if (start) {
        // A refusal of a retry cannot settle a start that was already pending before this call.
        const handle = this.#jobs.get(name);
        if (explicit && sameStart(handle?.start, start)) return;
        this.#jobs.set(name, { ...handle, start });
        this.#save(false);
        return () => {
          if (!sibling && release()) this.resolved(name, start);
        };
      }
      if (job) this.#confirm(name, job);
      return;
    };
  }

  #confirm(name: string, job: Job): void {
    // If writing the ID fails, the pending key can still recover it after a reload.
    const replaces = this.#jobs.has(name) && !this.#jobs.get(name)?.start;
    this.#jobs.set(name, job.key === undefined ? { id: job.id } : { id: job.id, key: job.key });
    job.rememberedAs(name);
    this.#save(replaces);
  }

  /** A lookup may finish after a replacement, a forget or another successful lookup. */
  resolved(name: string, start: Start, job?: Job): void {
    const handle = this.get(name);
    if (!handle || !sameStart(handle.start, start)) return;
    if (job) this.#confirm(name, job);
    else {
      delete handle.start;
      if (!handle.id) this.#jobs.delete(name);
      this.#save();
    }
  }

  get(name: string): Handle | undefined {
    this.#load();
    return this.#jobs.get(name);
  }

  /** Only the names, also before anybody knows who is signed in. Nobody gets a job by its name alone. */
  names(): string[] {
    this.#load();
    try {
      if (!this.#visitor && this.owner === undefined) return JSON.parse(this.#storage!().getItem(this.#name)!).jobs.map(([name]: [string]) => name);
    } catch {
      // Nothing is stored, or nothing that can be read.
    }
    return [...this.#jobs.keys()];
  }

  forget(name: string, job?: Job): void {
    if (!job) {
      this.#starting.get(name)?.();
      this.#shared()?.delete(JSON.stringify([this.#name, name]));
    }
    const handle = this.get(name);
    if (!handle || (job && (job.id !== handle.id || job.key !== handle.key))) return;
    if (job && handle.start) this.#jobs.set(name, { start: handle.start });
    else this.#jobs.delete(name);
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

  #shared(): Map<string, Turn> | undefined {
    if (!this.#storage || this.#blocked) return;
    try {
      // A store may have several accessors, or one accessor may wrap it afresh on each call.
      const store = this.#storage();
      const slots = pending.get(store) ?? pending.get(this.#storage) ?? new Map<string, Turn>();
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
        const { id, key, start } = handle ?? {};
        const saved: Handle = {};
        if (typeof id === 'string' && jobId.test(id) && (this.#visitor ? isJobKey(key) : key === undefined)) {
          saved.id = id.toLowerCase();
          if (key !== undefined) saved.key = key;
        } else if (id !== undefined || key !== undefined) invalid = true;
        if (start !== undefined) {
          const { type, key } = start ?? {};
          if (typeof type === 'string' && /^[a-z0-9][a-z0-9.-]{0,62}$/.test(type) && isJobKey(key, this.#visitor)) {
            saved.start = { type, key };
          } else invalid = true;
        }
        if (saved.id || saved.start) this.#jobs.set(name, saved);
        else invalid = true;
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
    try { this.#onError?.(new PortaqorError(code, 'Saved jobs unavailable.')); }
    catch (error) { report(error); }
  }
}

function sameStart(previous: Start | undefined, start: Start): boolean {
  return previous?.key === start.key && previous.type === start.type;
}
