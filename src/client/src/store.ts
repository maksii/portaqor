import { PortaqorError } from './errors.ts';
import type { TabStorage, TabStore } from './types.ts';

/** Values that the page keeps in its tab for the signed-in user. One item of the storage holds them all, so nothing of an earlier user stays. */
export class TabData {
  readonly #key: string;
  readonly #user: () => Promise<string>;
  readonly #stores = new Set<() => TabStorage>();
  #owner: string | undefined;
  /** The user is known and has not signed out, so a value can be stored without waiting. */
  #confirmed = false;
  #session = 0;

  /** The function confirms the current session with each call and rejects when nobody is signed in. */
  constructor(key: string, user: () => Promise<string>, storage?: () => TabStorage) {
    // A previous page may have saved drafts or queued writes even if this one never opens them.
    if (storage) this.#stores.add(storage);
    this.#key = key;
    this.#user = user;
  }

  store<T>(name: string | number, storage: () => TabStorage): TabStore<T> {
    this.#stores.add(storage);
    const update = (change: (value: T | undefined) => T | undefined, readOnly = false) => {
      if (!this.#confirmed) return false;
      const values = attempt(() => {
        const text = storage().getItem(this.#key);
        if (!text) return new Map();
        const { owner, values } = parse(text);
        if (owner === this.#owner) return new Map(values);
        storage().removeItem(this.#key);
        return new Map();
      });
      const before = values.get(name);
      const after = change(before);
      if (!this.#confirmed) return false;
      if (readOnly || (after === before && typeof before !== 'object')) return true;
      if (after === undefined) values.delete(name);
      else values.set(name, after);
      attempt(() => {
        if (values.size) storage().setItem(this.#key, JSON.stringify({ owner: this.#owner, values: [...values] }));
        else storage().removeItem(this.#key);
      });
      return true;
    };
    const set = async (value?: T) => {
      await this.#confirm();
      update(() => value);
    };
    return {
      get: async () => {
        let found: T | undefined;
        await this.#confirm();
        update(value => found = value, true);
        return found;
      },
      set, remove: () => set(), update,
    };
  }

  /** Whether a value of this name is stored, for whomever. Asks nobody who is signed in. */
  has(name: string | number, storage: () => TabStorage): boolean {
    try {
      return !!parse(storage().getItem(this.#key) ?? '').values?.some(([stored]) => stored === name);
    } catch {
      return false;
    }
  }

  /** Lets later values be stored without waiting. */
  async prepare(user: string): Promise<void> {
    const session = this.#session;
    const hash = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(this.#key + user));
    if (session !== this.#session) return;
    this.#owner = btoa(String.fromCodePoint(...new Uint8Array(hash)));
    this.#confirmed = true;
  }

  /** After a sign-out. An old client may hear of it when the next user has stored something already. */
  clear(signedOut: boolean): void {
    this.#confirmed = false;
    this.#session++;
    if (!signedOut) return;
    for (const storage of this.#stores) {
      try {
        const text = storage().getItem(this.#key);
        if (text && (!this.#owner || parse(text).owner === this.#owner)) storage().removeItem(this.#key);
      } catch {
        // Without storage there is nothing to clear. The next user's client compares the owner anyway.
      }
    }
  }

  async #confirm(): Promise<void> {
    const user = await this.#user();
    if (this.#confirmed) return;
    await this.prepare(user);
    if (!this.#confirmed) await this.#user();
  }
}

function parse(text: string): { owner?: unknown; values?: [string | number, unknown][] } {
  try {
    const { owner, values } = JSON.parse(text);
    return { owner, values: values.filter(Array.isArray) };
  } catch {
    return {};
  }
}

function attempt<T>(use: () => T): T {
  try {
    return use();
  } catch {
    throw new PortaqorError('unavailable', 'Tab storage unavailable.');
  }
}
