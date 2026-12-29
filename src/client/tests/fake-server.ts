// A small stand-in for one portal and one Portaqor, on two addresses like in reality. Everything in it is invented.
import { randomUUID } from 'node:crypto';
import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';

export const ada = '0c000000-0000-4000-8000-000000000001';
export const bram = '0c000000-0000-4000-8000-000000000002';

export interface Call {
  method: string;
  path: string;
  headers: Record<string, string | undefined>;
  body: string;
  /** Parsed body, or the `input` part of a call with a file. */
  json: any;
  /** Names of the parts of a call with a file, in their order. */
  parts: string[];
}

export interface Answer {
  status?: number;
  headers?: Record<string, string>;
  json?: unknown;
  text?: string;
  /** Closes the connection without an answer. */
  drop?: boolean;
  /** Never answers. */
  hang?: boolean;
}

export type Handler = (call: Call) => Answer | Promise<Answer>;

export function problem(status: number, code: string, more: object = {}, headers: Record<string, string> = {}): Answer {
  return {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers },
    json: { type: 'about:blank', title: `Title of ${code}`, status, code, reference: '7KQ2-M4XD', ...more },
  };
}

/** One open stream. */
export class FakeStream {
  readonly call: Call;
  readonly #response: ServerResponse;
  closed = false;

  constructor(call: Call, response: ServerResponse) {
    this.call = call;
    this.#response = response;
    response.on('close', () => (this.closed = true));
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store, no-transform' });
    response.flushHeaders();
  }

  send(event: string, data: unknown, id?: string): void {
    this.raw(`${id === undefined ? '' : `id: ${id}\n`}event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
  }

  raw(text: string | Uint8Array): void {
    this.#response.write(text);
  }

  end(reason?: string): void {
    if (reason !== undefined) {
      this.send('end', { reason });
    }
    // Two scheduled callbacks can run before Node emits close.
    this.closed = true;
    this.#response.end();
  }

  /** Breaks the connection off. */
  drop(): void {
    this.closed = true;
    this.#response.destroy();
  }
}

const base64url = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');

export class Fake {
  // The portal
  /** A test with independent browser sessions can resolve the user from the portal cookie. */
  user: string | null | ((call: Call) => string | null) = ada;
  /** Seconds that a token lives. */
  lifetime = 900;
  /** Seconds by which the clock of the server is ahead of the visitor's. */
  skew = 0;
  tokenRequests: URLSearchParams[] = [];
  tokenAnswer: ((form: URLSearchParams) => Answer | undefined | Promise<Answer | undefined>) | undefined;
  tokenDelay = 0;
  /** Milliseconds between two parts of a body that arrives, so that an upload takes time. */
  uploadDelay = 0;
  /** Paths that were asked from the portal. */
  visits: string[] = [];
  /** Further paths of the portal, for browser tests. */
  pages: Record<string, Answer> = {};

  // Portaqor
  calls: Call[] = [];
  operations: Record<string, Handler> = {};
  jobs = new Map<string, Record<string, unknown>>();
  /** How a new stream starts. */
  onStream: (stream: FakeStream) => void = stream => stream.send('ready', { refused: [] }, '1');
  /** Answers a request for events that must not be a stream, or replaces the stream when it returns something. */
  onPoll: Handler = () => ({ json: { events: [], position: '1', reset: null, refused: [] } });
  onOpen: Handler | undefined;
  /** Replaces the default empty notification inbox. */
  onNotifications: Handler | undefined;
  /** Replaces the answer to a read of a job when it returns something. */
  onRead: Handler | undefined;
  onStart: Handler | undefined;
  onLookup: Handler | undefined;
  streams: FakeStream[] = [];
  /** Permission checks of the browser (CORS). */
  preflights = 0;
  /** Tokens that the server refused. */
  refusedTokens = 0;

  readonly #ends = new Map<string, number>();
  readonly #portal = createServer((request, response) => void this.#handle(request, response, this.#servePortal));
  readonly #api = createServer((request, response) => void this.#handle(request, response, this.#serveApi));

  async start(): Promise<this> {
    await Promise.all([this.#portal, this.#api].map(server => new Promise<void>(done => server.listen(0, '127.0.0.1', done))));
    return this;
  }

  async stop(): Promise<void> {
    await Promise.all(
      [this.#portal, this.#api].map(server => {
        server.closeAllConnections();
        return new Promise(done => server.close(done));
      }),
    );
  }

  get portalUrl(): string {
    return address(this.#portal);
  }

  get apiUrl(): string {
    return address(this.#api);
  }

  get lastStream(): FakeStream {
    const stream = this.streams.at(-1);
    if (!stream) {
      throw new Error('No stream was opened.');
    }
    return stream;
  }

  callsTo(path: string): Call[] {
    return this.calls.filter(call => call.path === `/v1/customers/${path}`);
  }

  /** Lets every token that was given out end now. */
  expireTokens(): void {
    this.#ends.clear();
  }

  token(user: string, form: URLSearchParams): string {
    const issued = Math.floor(Date.now() / 1000) + this.skew;
    const claims = {
      sub: user,
      iss: new URL(this.portalUrl).host,
      aud: form.get('client_id'),
      appid: form.get('client_id'),
      iat: issued,
      nbf: issued,
      exp: issued + this.lifetime,
      given_name: 'Zoë',
      jti: randomUUID(),
    };
    const header = { typ: 'JWT', alg: 'RS256', nonce: form.get('nonce') };
    const token = `${base64url(header)}.${base64url(claims)}.c2lnbmF0dXJl`;
    this.#ends.set(token, performance.now() + this.lifetime * 1000);
    return token;
  }

  readonly #handle = async (
    request: IncomingMessage,
    response: ServerResponse,
    serve: (call: Call, response: ServerResponse) => Promise<Answer | undefined>,
  ): Promise<void> => {
    try {
      const answer = await serve(await readCall(request, this.uploadDelay), response);
      if (!answer || answer.hang) {
        return;
      }
      if (answer.drop) {
        response.destroy();
        return;
      }
      const body = answer.json === undefined ? (answer.text ?? '') : JSON.stringify(answer.json);
      response.writeHead(answer.status ?? 200, { 'Content-Type': 'application/json', ...answer.headers }).end(body);
    } catch (error) {
      response.writeHead(500, { 'Content-Type': 'text/plain' }).end(String(error));
    }
  };

  readonly #servePortal = async (call: Call): Promise<Answer> => {
    this.visits.push(call.path);
    if (call.path !== '/_services/auth/token') {
      return this.pages[call.path] ?? { status: 404, text: 'Not found', headers: { 'Content-Type': 'text/plain' } };
    }
    const form = new URLSearchParams(call.body);
    this.tokenRequests.push(form);
    if (this.tokenDelay) {
      await new Promise(done => setTimeout(done, this.tokenDelay));
    }
    const special = await this.tokenAnswer?.(form);
    if (special) {
      return special;
    }
    if (call.method !== 'POST' || call.headers['x-requested-with'] !== 'XMLHttpRequest') {
      return { status: 302, headers: { Location: '/SignIn' } };
    }
    const user = typeof this.user === 'function' ? this.user(call) : this.user;
    if (user === null) {
      return { headers: { 'Content-Type': 'text/html', 'X-Responded-JSON': '{"status":401}' }, text: '' };
    }
    return {
      headers: { 'Content-Type': 'application/jwt', state: form.get('state') ?? '', expires_in: String(this.lifetime) },
      text: this.token(user, form),
    };
  };

  readonly #serveApi = async (call: Call, response: ServerResponse): Promise<Answer | undefined> => {
    response.setHeader('Vary', 'Origin');
    if (call.headers['origin']) {
      response.setHeader('Access-Control-Allow-Origin', call.headers['origin']);
      response.setHeader('Access-Control-Expose-Headers', 'Retry-After, Content-Disposition');
    }
    if (call.method === 'OPTIONS') {
      this.preflights++;
      response.setHeader('Access-Control-Allow-Methods', 'GET, POST');
      response.setHeader(
        'Access-Control-Allow-Headers',
        'authorization, content-type, idempotency-key, portaqor-client, portaqor-info, portaqor-job-key',
      );
      response.setHeader('Access-Control-Max-Age', '7200');
      return { status: 204 };
    }
    this.calls.push(call);
    const token = call.headers['authorization']?.replace(/^Bearer /, '');
    if (token !== undefined && !((this.#ends.get(token) ?? 0) > performance.now())) {
      this.refusedTokens++;
      return problem(401, 'sign_in');
    }
    const [kind = '', name = '', action] = call.path.replace('/v1/customers/', '').split('/');
    if (kind === 'operations') {
      return (this.operations[name] ?? (() => problem(403, 'denied')))(call);
    }
    if (kind === 'notifications') {
      if (call.method !== 'POST' || token === undefined) return problem(403, 'denied');
      return this.onNotifications?.(call) ?? { json: { notifications: [], leaseSeconds: 30 } };
    }
    if (kind === 'events') {
      const special = await this.onOpen?.(call);
      if (special) {
        return special;
      }
      if (call.headers['accept']?.startsWith('application/json; presence=')) {
        return this.onPoll(call);
      }
      const stream = new FakeStream(call, response);
      this.streams.push(stream);
      this.onStream(stream);
      return undefined;
    }
    if (kind === 'jobs' && call.method === 'GET') {
      const special = await this.onRead?.(call);
      if (special) {
        return special;
      }
      const job = this.jobs.get(name);
      return name === '' ? { json: { items: [...this.jobs.values()] } } : job ? { json: job } : problem(403, 'denied');
    }
    if (kind === 'job-starts' && call.method === 'POST') return this.onLookup?.(call) ?? { status: 204 };
    if (kind === 'jobs' && action === undefined) {
      if (this.onStart) return this.onStart(call);
      const id = randomUUID();
      this.jobs.set(id, { id, type: name, state: 'queued', version: 1 });
      return { status: 202, json: { id } };
    }
    return kind === 'jobs' ? { status: 202, json: {} } : problem(403, 'denied');
  };
}

function address(server: Server): string {
  return `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
}

async function readCall(request: IncomingMessage, delay: number): Promise<Call> {
  const chunks: Buffer[] = [];
  for await (const chunk of request) {
    chunks.push(chunk as Buffer);
    if (delay) await new Promise(done => setTimeout(done, delay));
  }
  const body = Buffer.concat(chunks).toString('utf8');
  const parts = [...body.matchAll(/Content-Disposition: form-data; name="([^"]*)"/g)].map(match => match[1] ?? '');
  const json = parts.length > 0 ? /application\/json\r\n\r\n([^]*?)\r\n--/.exec(body)?.[1] : body;
  return {
    method: request.method ?? '',
    path: (request.url ?? '').split('?')[0] ?? '',
    headers: request.headers as Record<string, string | undefined>,
    body,
    json: json?.startsWith('{') ? JSON.parse(json) : undefined,
    parts,
  };
}
