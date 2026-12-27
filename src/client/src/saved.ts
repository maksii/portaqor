import { PortaqorError } from './errors.ts';
import { jobId, type Job } from './job.ts';
import type { ClientOptions } from './types.ts';

/** Only the handle belongs in the tab, never the token, input, result or progress. */
type Handle = { id: string; key?: string };

/** A client keeps its own handles unless the page explicitly supplies tab storage. */
export class SavedJobs {
  readonly #name: string;
  readonly #visitor: boolean;
  readonly #onError: ClientOptions['onStorageError'];
  readonly #starting = new Map<string, symbol>();
  #storage: ClientOptions['jobStorage'];
  #jobs = new Map<string, Handle>();
  owner: string | undefined;

  constructor(base: string, options: ClientOptions) {
    this.#name = JSON.stringify(['portaqor.jobs', base, options.clientId]);
    this.#visitor = options.clientId === undefined;
    this.#storage = options.jobStorage;
    this.#onError = options.onStorageError;
  }

  /** Only the latest start may replace the slot, even if an earlier answer arrives last. */
  starting(name: string): (job?: Job) => void {
    const turn = Symbol();
    this.#starting.set(name, turn);
    return job => {
      if (this.#starting.get(name) !== turn) return;
      this.#starting.delete(name);
      if (!job) return;
      this.#load();
      this.#jobs.set(name, job.key === undefined ? { id: job.id } : { id: job.id, key: job.key });
      this.#save();
    };
  }

  get(name: string): Handle | undefined {
    this.#load();
    return this.#jobs.get(name);
  }

  forget(name: string, job?: Job): void {
    if (!job) this.#starting.delete(name);
    const handle = this.get(name);
    if (!handle || (job && (job.id !== handle.id || job.key !== handle.key))) return;
    this.#jobs.delete(name);
    this.#save();
  }

  clear(signedOut: boolean): void {
    this.#starting.clear();
    this.#jobs.clear();
    if (signedOut && this.#storage) {
      try {
        const storage = this.#storage();
        const text = storage.getItem(this.#name);
        // A delayed sign-out in an old client may arrive after the next user saved a job.
        if (this.owner !== undefined && text && JSON.parse(text).owner !== this.owner) return;
        storage.removeItem(this.#name);
      } catch {
        this.#save();
      }
    }
  }

  #load(): void {
    if (!this.#storage) return;
    let text: string | null;
    try {
      text = this.#storage().getItem(this.#name);
    } catch {
      this.#unavailable();
      return;
    }
    this.#jobs.clear();
    if (text === null) return;
    try {
      const { owner, jobs } = JSON.parse(text);
      if (owner !== this.owner) return;
      if (!Array.isArray(jobs)) throw new Error();
      for (const [name, { id, key }] of jobs) {
        if (typeof name !== 'string' || typeof id !== 'string' || !jobId.test(id)
          || (this.#visitor ? typeof key !== 'string' || !/^[\w-]{43}$/.test(key) : key !== undefined)) throw new Error();
        this.#jobs.set(name, key === undefined ? { id } : { id, key });
      }
    } catch {
      this.#jobs.clear();
      this.#save();
      this.#warn('invalid');
    }
  }

  #save(): void {
    if (!this.#storage) return;
    try {
      if (this.#jobs.size) this.#storage().setItem(this.#name, JSON.stringify({ owner: this.owner, jobs: [...this.#jobs] }));
      else this.#storage().removeItem(this.#name);
    } catch {
      // A full store may still allow removing an obsolete handle.
      try { this.#storage().removeItem(this.#name); } catch { /* Storage is blocked. */ }
      this.#unavailable();
    }
  }

  #unavailable(): void {
    this.#storage = undefined;
    this.#warn('unavailable');
  }

  #warn(code: 'invalid' | 'unavailable'): void {
    try { this.#onError?.(new PortaqorError(code, 'The saved jobs in this tab could not be used.')); }
    catch (error) { reportError(error); }
  }
}
