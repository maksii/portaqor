import { asRecord, isJson, PortaqorError, retryAfter } from './errors.ts';
import { now, orAborted, since, times, type Moment } from './time.ts';
import type { ClientOptions } from './types.ts';

interface Token {
  user: string;
  value: string;
  /** Taken before the request was sent, so the age is never too low. */
  requested: Moment;
  lifetime: number;
}

export interface TokenHooks {
  /** False when the user has been away for so long that the portal session must be left to end. */
  mayRenew(): boolean;
  /** Resolves when the portal may be asked again. */
  turn(signal: AbortSignal): Promise<void>;
  /** The visitor signed in, possibly after signing out. */
  known(user: string): void;
  /** The visitor is signed out, or is somebody else now. */
  lost(error: PortaqorError, notify: boolean): void;
}

/** Gets portal tokens, keeps the newest one in memory and sends one request at a time for all calls. */
export class TokenSource {
  readonly #clientId: string;
  readonly #hooks: TokenHooks;
  readonly #provider: ClientOptions['tokenProvider'];
  readonly #closed = new AbortController();
  #token: Token | undefined;
  #request: Promise<string> | undefined;
  #attempt: AbortController | undefined;
  #hint: string | null | undefined;
  #user: string | undefined;
  #signedIn = false;
  #forceRefresh = false;

  constructor(clientId: string, hooks: TokenHooks, provider?: ClientOptions['tokenProvider']) {
    this.#clientId = clientId;
    this.#hooks = hooks;
    this.#provider = provider;
  }

  /** A token that is still valid for the given time, or for half of its life if that is shorter. */
  get(needed: number): Promise<string> {
    const token = this.#token;
    if (!this.#request && token && token.lifetime - since(token.requested) > Math.min(needed, token.lifetime / 2)) {
      return Promise.resolve(token.value);
    }
    return this.#renew();
  }

  /** Forgets a token that the server refused, unless a newer one has replaced it already. */
  discard(value: string): void {
    if (this.#token?.value === value) {
      this.#token = undefined;
    }
  }

  close(error: PortaqorError): void {
    this.#closed.abort(error);
    this.#token = undefined;
  }

  /** Asks the portal again who is signed in. The result arrives through the hooks. */
  check(olderThan = 0): void {
    if (!this.#signedIn && !this.#request) return;
    if (olderThan && (!this.#token || since(this.#token.requested) < olderThan)) return;
    this.#recheck();
  }

  /** Whether live updates must pause while this tab confirms a change reported by another one. */
  compare(user: string | null): boolean {
    if (user === this.#user || user === this.#hint || (!this.#signedIn && !this.#request)) return false;
    this.#hint = user;
    // Simultaneously opened tabs usually see the same user. Compare the first answer before asking twice.
    if (user !== null && this.#user === undefined) return false;
    this.#recheck();
    return true;
  }

  #recheck(): void {
    // Even when the check fails, the previous account's token must never be a fallback.
    this.#token = undefined;
    this.#forceRefresh = true;
    this.#attempt?.abort();
    this.#renew().catch(() => undefined);
  }

  #renew(): Promise<string> {
    return (this.#request ??= this.#load().finally(() => {
      this.#request = undefined;
      this.#hint = undefined;
    }));
  }

  /** Everyone waiting shares the replacement if the page wakes or another tab changes accounts. */
  async #load(): Promise<string> {
    for (;;) {
      if (!this.#hooks.mayRenew()) throw new PortaqorError('idle', 'No input for a long time.');
      await this.#hooks.turn(this.#closed.signal);
      this.#closed.signal.throwIfAborted();
      const attempt = this.#attempt = new AbortController();
      const signal = AbortSignal.any([this.#closed.signal, attempt.signal, AbortSignal.timeout(times.tokenRequest)]);
      const started = now();
      try {
        const token = await (this.#provider ? this.#provided(this.#provider, signal) : this.#fetch(signal, started));
        if (attempt.signal.aborted) continue;
        this.#closed.signal.throwIfAborted();
        // A sleeping browser can suspend the abort timer for longer than the token's entire lifetime.
        if (since(started) >= times.tokenRequest || since(token.requested) >= token.lifetime) {
          this.#forceRefresh = true;
          throw new PortaqorError('network', 'The token request took too long.');
        }
        if (this.#user === undefined && this.#hint && this.#hint !== token.user) {
          // Pin the account the call started under, but confirm it before sending any work.
          this.#user = token.user;
          continue;
        }
        return this.#accept(token);
      } catch (error) {
        this.#closed.signal.throwIfAborted();
        if (!attempt.signal.aborted) throw error;
      } finally {
        this.#attempt = undefined;
      }
    }
  }

  async #fetch(signal: AbortSignal, requested: Moment): Promise<Token> {
    const state = randomText(15);
    const nonce = randomText(15);
    let response: Response;
    let body: string;
    try {
      response = await fetch(new URL('/_services/auth/token', location.origin), {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        // A redirect leads to the sign-in page. Followed, it would look like a success with HTML.
        redirect: 'manual',
        headers: { 'X-Requested-With': 'XMLHttpRequest' },
        body: new URLSearchParams({ client_id: this.#clientId, response_type: 'token', state, nonce }),
        signal,
      });
      body = await response.text();
      signal.throwIfAborted();
    } catch {
      throw new PortaqorError('network', 'The portal could not be reached.');
    }

    this.#closed.signal.throwIfAborted();
    // The order matters: a signed-out visitor also gets status 200.
    if (response.headers.has('X-Responded-JSON') || response.type === 'opaqueredirect') {
      throw this.#lose(new PortaqorError('sign_in', 'Nobody is signed in to the portal.', { status: 401 }));
    }
    const { status } = response;
    const busy = status === 408 || status === 429;
    if (!busy && isJson(response)) {
      const refusal = portalRefusal(body, status);
      if (refusal) throw refusal;
    }
    if (busy || status >= 500) {
      throw new PortaqorError('network', 'The portal cannot answer.', { status, retryAfter: retryAfter(response) });
    }
    if (status !== 200 || !response.headers.get('Content-Type')?.toLowerCase().startsWith('application/jwt')) {
      throw wrongAnswer(status);
    }
    const value = body.trim();
    const { header, claims } = decode(value);
    const lifetime = Number(response.headers.get('expires_in')) * 1000;
    if (
      response.headers.get('state') !== state ||
      header['nonce'] !== nonce ||
      claims['aud'] !== this.#clientId ||
      typeof claims['sub'] !== 'string' || !claims['sub'].trim() ||
      !Number.isFinite(lifetime) ||
      !(lifetime > 0)
    ) {
      throw wrongAnswer(response.status);
    }

    return { user: claims['sub'], value, requested, lifetime };
  }

  /** The host owns the sign-in flow. The backend still verifies the token and authorizes every request. */
  async #provided(provider: NonNullable<ClientOptions['tokenProvider']>, signal: AbortSignal): Promise<Token> {
    let value: string | null;
    try {
      const forceRefresh = this.#forceRefresh || this.#user !== undefined;
      value = await orAborted(provider({ clientId: this.#clientId, signal, forceRefresh }), signal);
      signal.throwIfAborted();
    } catch (error) {
      this.#closed.signal.throwIfAborted();
      // Never pass through provider exception details, which may contain a token.
      if (error instanceof PortaqorError && (error.code === 'limited' || error.code === 'unavailable' || error.code === 'network')) {
        throw new PortaqorError(error.code, error.code, { retryAfter: error.retryAfter, status: error.status });
      }
      throw new PortaqorError('network', 'The token provider could not answer.');
    }
    this.#closed.signal.throwIfAborted();
    if (value === null) throw this.#lose(new PortaqorError('sign_in', 'The host session has ended.', { status: 401 }));
    if (typeof value !== 'string') throw wrongAnswer(0);
    const { claims } = decode(value);
    const { sub, aud, exp } = claims;
    const requested = now();
    const lifetime = typeof exp === 'number' ? exp * 1000 - requested.wall : 0;
    if (!Number.isFinite(lifetime) || lifetime <= 0 || aud !== this.#clientId || typeof sub !== 'string' || !sub.trim()) {
      throw wrongAnswer(0);
    }
    return { user: sub, value, requested, lifetime };
  }

  #accept(token: Token): string {
    const { user } = token;
    if (this.#user !== undefined && this.#user !== user) {
      throw this.#lose(new PortaqorError('other_user', 'Another user has signed in to the portal.', { status: 401 }));
    }
    this.#token = token;
    if (!this.#signedIn) {
      this.#user = user;
      this.#signedIn = true;
      this.#hooks.known(user);
    }
    return token.value;
  }

  #lose(error: PortaqorError): PortaqorError {
    this.#token = undefined;
    this.#signedIn = false;
    this.#hooks.lost(error, this.#hint === undefined);
    return error;
  }
}

function portalRefusal(body: string, status: number): PortaqorError | undefined {
  let refusal: Record<string, unknown> = {};
  try {
    refusal = asRecord(JSON.parse(body));
  } catch {
    // Fall back to the status.
  }
  const { ErrorId, CorrelationId } = refusal;
  // A temporary 5xx from a proxy can also be JSON. Only an explicit portal error ends the subscription.
  if (status >= 500 && typeof ErrorId !== 'string') return undefined;
  return new PortaqorError(
    'configuration',
    `The portal gives no token: ${typeof ErrorId === 'string' ? ErrorId : status}`,
    { status, reference: typeof CorrelationId === 'string' ? CorrelationId : undefined },
  );
}

function wrongAnswer(status: number): PortaqorError {
  return new PortaqorError('configuration', 'The portal gave an unexpected answer to the token request.', { status });
}

/** Reads the two JSON parts. The signature is for the server to check; the page only compares its own values. */
function decode(token: string): { header: Record<string, unknown>; claims: Record<string, unknown> } {
  try {
    if (/^[\w-]+\.[\w-]+\.[\w-]+$/.test(token)) {
      const [header, claims] = token.split('.');
      return { header: decodePart(header), claims: decodePart(claims) };
    }
  } catch {
    // Handled like a token with missing values.
  }
  return { header: {}, claims: {} };
}

function decodePart(part = ''): Record<string, unknown> {
  const bytes = Uint8Array.from(atob(part.replaceAll('-', '+').replaceAll('_', '/')), char => char.charCodeAt(0));
  return asRecord(JSON.parse(new TextDecoder().decode(bytes)));
}

/** Random bytes as Base64url text without padding. */
export function randomText(bytes: number): string {
  const text = String.fromCharCode(...crypto.getRandomValues(new Uint8Array(bytes)));
  return btoa(text).replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '');
}
