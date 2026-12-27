import type { ClientOptions } from './types.ts';

/** Use the same boundaries for sign-in hints and saved jobs. Preserve the original portal storage key. */
export function sessionKey(prefix: string, base: string, { clientId, tokenProvider, sessionScope }: ClientOptions): string {
  return JSON.stringify([prefix, base, clientId, ...(tokenProvider || sessionScope !== undefined ? [!!tokenProvider, sessionScope] : [])]);
}

/** A hint asks this tab to check its own session. It never authenticates the user. */
export class Tabs {
  readonly #channel: BroadcastChannel | undefined;
  readonly #legacy: BroadcastChannel | undefined;

  constructor(base: string, options: ClientOptions, compare: (user: string | null) => void) {
    this.#channel = listen(sessionKey('portaqor.session', base, options), compare);
    // Previous portal clients share an unscoped channel. Listen for changes, without notifying unrelated apps.
    if (!options.tokenProvider && options.sessionScope === undefined) this.#legacy = listen('portaqor', compare);
  }

  announce(user: string | null): void {
    try {
      this.#channel?.postMessage({ user });
    } catch {
      // A blocked channel must not prevent signing in or clearing private data on sign-out.
    }
  }

  close(): void {
    this.#channel?.close();
    this.#legacy?.close();
  }
}

function listen(name: string, compare: (user: string | null) => void): BroadcastChannel | undefined {
  try {
    const channel = new BroadcastChannel(name);
    channel.onmessage = ({ data }: MessageEvent<{ user?: unknown } | null>) => {
      const user = data?.user;
      if (user === null || (typeof user === 'string' && user.trim())) compare(user);
    };
    return channel;
  } catch {
    // When channels are unavailable, each tab still checks on return and renews its own token.
    return undefined;
  }
}
