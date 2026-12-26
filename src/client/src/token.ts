import { asRecord, PortaqorError } from './errors.ts';
import { now, since, times, type Moment } from './time.ts';

interface Token {
  value: string;
  /** Taken before the request was sent, so the age is never too low. */
  requested: Moment;
  lifetime: number;
}

export interface TokenHooks {
  /** False when the user has been away for so long that the portal session must be left to end. */
  mayRenew(): boolean;
  /** Resolves when the portal may be asked again. */
  turn(): Promise<void>;
  /** The visitor became known for the first time. */
  known(user: string): void;
  /** The visitor is signed out, or is somebody else now. */
  lost(error: PortaqorError): void;
}

/** Gets portal tokens, keeps the newest one in memory and sends one request at a time for all calls. */
export class TokenSource {
  readonly #clientId: string;
  readonly #hooks: TokenHooks;
  #token: Token | undefined;
  #request: Promise<string> | undefined;
  #user: string | undefined;

  constructor(clientId: string, hooks: TokenHooks) {
    this.#clientId = clientId;
    this.#hooks = hooks;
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

  clear(): void {
    this.#token = undefined;
  }

  /** Asks the portal again who is signed in. The result arrives through the hooks. */
  check(olderThan = 0): void {
    if (this.#token && since(this.#token.requested) >= olderThan) {
      // A failure that is not about the user shows up again in the next call.
      this.#renew().catch(() => undefined);
    }
  }

  /** Another tab saw this user. A different one is only a reason to ask the portal, never a proof. */
  compare(user: unknown): void {
    if (user !== this.#user) {
      this.check();
    }
  }

  #renew(): Promise<string> {
    if (!this.#request && !this.#hooks.mayRenew()) {
      return Promise.reject(new PortaqorError('idle', 'No input for a long time.'));
    }
    return (this.#request ??= this.#hooks
      .turn()
      .then(() => this.#fetch())
      .finally(() => {
        this.#request = undefined;
      }));
  }

  async #fetch(): Promise<string> {
    const state = randomText(15);
    const nonce = randomText(15);
    const requested = now();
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
        signal: AbortSignal.timeout(times.tokenRequest),
      });
      body = await response.text();
    } catch {
      throw new PortaqorError('network', 'The portal could not be reached.');
    }

    // The order matters: a signed-out visitor also gets status 200.
    if (response.headers.has('X-Responded-JSON') || response.type === 'opaqueredirect') {
      throw this.#lose(new PortaqorError('sign_in', 'Nobody is signed in to the portal.', { status: 401 }));
    }
    // A busy or slow portal, also when it explains itself in JSON: nothing is wrong with the settings.
    if (response.status === 408 || response.status === 429) {
      throw new PortaqorError('network', 'The portal cannot answer.', { status: response.status });
    }
    const type = response.headers.get('Content-Type') ?? '';
    if (type.startsWith('application/json')) {
      throw portalRefusal(body, response.status);
    }
    if (response.status >= 500) {
      throw new PortaqorError('network', 'The portal cannot answer.', { status: response.status });
    }
    if (response.status !== 200 || !type.startsWith('application/jwt')) {
      throw wrongAnswer(response.status);
    }
    const value = body.trim();
    const { header, claims } = decode(value);
    const lifetime = Number(response.headers.get('expires_in')) * 1000;
    if (
      response.headers.get('state') !== state ||
      header['nonce'] !== nonce ||
      claims['aud'] !== this.#clientId ||
      typeof claims['sub'] !== 'string' ||
      !(lifetime > 0)
    ) {
      throw wrongAnswer(response.status);
    }

    const user = claims['sub'];
    if (this.#user !== undefined && this.#user !== user) {
      throw this.#lose(new PortaqorError('other_user', 'Another user has signed in to the portal.', { status: 401 }));
    }
    this.#token = { value, requested, lifetime };
    if (this.#user === undefined) {
      this.#user = user;
      this.#hooks.known(user);
    }
    return value;
  }

  #lose(error: PortaqorError): PortaqorError {
    this.#token = undefined;
    this.#hooks.lost(error);
    return error;
  }
}

function portalRefusal(body: string, status: number): PortaqorError {
  let refusal: Record<string, unknown> = {};
  try {
    refusal = asRecord(JSON.parse(body));
  } catch {
    // The status alone still says that the portal refused the request.
  }
  const { ErrorId, CorrelationId } = refusal;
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
