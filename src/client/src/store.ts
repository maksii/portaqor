import { PortaqorError } from './errors.ts';
import type { TabStorage, TabStore } from './types.ts';

/** Values that the page keeps in its tab for the signed-in user. One item of the storage holds them all, so nothing of an earlier user stays. */
export class TabData {
  readonly #key: string;
  readonly #user: () => Promise<string>;
  readonly #stores = new Set<() => TabStorage>();
  #owner: string | undefined;

  /** The function confirms the current session with each call and rejects when nobody is signed in. */
  constructor(key: string, user: () => Promise<string>) {
    this.#key = key;
    this.#user = user;
  }

  store<T>(name: string, storage: () => TabStorage): TabStore<T> {
    this.#stores.add(storage);
    const set = async (value?: T) => {
      const values = await this.#read(storage);
      if (value === undefined) values.delete(name);
      else values.set(name, value);
      attempt(() => {
        if (values.size) storage().setItem(this.#key, JSON.stringify({ owner: this.#owner, values: [...values] }));
        else storage().removeItem(this.#key);
      });
    };
    return { get: async () => (await this.#read(storage)).get(name) as T | undefined, set, remove: () => set() };
  }

  /** After a sign-out. An old client may hear of it when the next user has stored something already. */
  clear(): void {
    for (const storage of this.#stores) {
      try {
        const text = storage().getItem(this.#key);
        if (text && (!this.#owner || parse(text).owner === this.#owner)) storage().removeItem(this.#key);
      } catch {
        // Without storage there is nothing to clear. The next user's client compares the owner anyway.
      }
    }
  }

  async #read(storage: () => TabStorage): Promise<Map<string, unknown>> {
    const user = await this.#user();
    const hash = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(this.#key + user));
    // The session may have ended meanwhile. From here on nothing waits, so no sign-out can come between.
    await this.#user();
    this.#owner = btoa(String.fromCharCode(...new Uint8Array(hash)));
    return attempt(() => {
      const text = storage().getItem(this.#key);
      if (!text) return new Map();
      const { owner, values } = parse(text);
      if (owner === this.#owner) return new Map(values);
      storage().removeItem(this.#key);
      return new Map();
    });
  }
}

function parse(text: string): { owner?: unknown; values?: [string, unknown][] } {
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
