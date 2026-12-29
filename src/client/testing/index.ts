// A small stand-in for one portal and one Portaqor, on two addresses like in reality. The client's own tests run against it, so it follows
// the protocol. It checks neither access nor input, and its tokens have no valid signature: never serve a real page with it.
import { createHash, randomUUID } from 'node:crypto';
import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';

/** Two invented contacts. The first one is signed in at the start. */
export const ada = '0c000000-0000-4000-8000-000000000001';
export const bram = '0c000000-0000-4000-8000-000000000002';

/** A request that has arrived. */
export interface Call {
  method: string;
  /** The fake contact whose token the service accepted. */
  contact?: string;
  /** Without the query. */
  path: string;
  query: Record<string, string>;
  headers: Record<string, string | undefined>;
  body: string;
  /** Parsed body, or the `input` part of a call with a file. */
  json: any;
  /** Names of the parts of a call with a file, in their order. */
  parts: string[];
}

export interface Answer {
  /** 200 by default. */
  status?: number;
  headers?: Record<string, string>;
  json?: unknown;
  text?: string;
  /** Content of a file. */
  bytes?: Uint8Array;
  /** Closes the connection without an answer. */
  drop?: boolean;
  /** Never answers. */
  hang?: boolean;
}

export type Handler = (call: Call) => Answer | Promise<Answer>;

/** An error as Portaqor answers it: `problem(409, 'conflict')`. */
export function problem(status: number, code: string, more: object = {}, headers: Record<string, string> = {}): Answer {
  return {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers },
    json: { type: 'about:blank', title: `Title of ${code}`, status, code, reference: '7KQ2-M4XD', ...more },
  };
}

const uploads = new WeakMap<Call, string>();

function requestInput(call: Call): string {
  return uploads.get(call) ?? JSON.stringify(call.json);
}

function requestKey(call: Call, path = call.path): string {
  return JSON.stringify([path, call.contact, call.headers['idempotency-key']]);
}

/** Gives a repeated request the first answer, like the server does: the work runs once for each idempotency key. */
export function once(work: Handler): Handler {
  const answers = new Map<string, { input: string; answer: Answer | Promise<Answer> }>();
  return call => {
    const key = requestKey(call);
    const input = requestInput(call);
    const previous = answers.get(key);
    if (previous) return previous.input === input ? previous.answer : problem(422, 'key_reused');
    const answer = work(call);
    answers.set(key, { input, answer });
    return answer;
  };
}

/** The events of the live protocol. */
export type LiveEvent = 'changed' | 'state' | 'presence' | 'message' | 'job' | 'notice';

/** A job as the followers of a scope see it. */
export interface FakeShownJob {
  id: string;
  type: string;
  state: 'queued' | 'running' | 'waiting';
  percent?: number;
  startedBy?: string;
}

/** What the fake needs of a request that a test tool has caught. The `Route` of Playwright fits. */
export interface RouteLike {
  request(): { method(): string; url(): string; headers(): Record<string, string>; postDataBuffer(): Uint8Array | null };
  fulfill(answer: { status: number; headers: Record<string, string>; body: any }): Promise<void>;
  abort(reason?: string): Promise<void>;
  fallback(): Promise<void>;
}

/** One open stream. */
export class FakeStream {
  readonly call: Call;
  readonly #response: ServerResponse;
  closed = false;

  /** @internal */
  constructor(call: Call, response: ServerResponse) {
    this.call = call;
    this.#response = response;
    response.on('close', () => (this.closed = true));
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store, no-transform' });
    response.flushHeaders();
  }

  send(event: string, data: unknown, id?: string): void {
    this.raw(frame(event, data, id));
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

const tokenPath = '/_services/auth/token';
/** What precedes the path of an operation, job or stream. */
const site = /^\/v1\/[^/]+\//;
/** Stands for an answer that stays open. */
const stream = Symbol('stream');

const base64url = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');

/** Starts a fake portal and a fake Portaqor on this computer. Call `stop()` at the end. */
export async function fakePortaqor(): Promise<FakePortaqor> {
  return new FakePortaqor().start();
}

/** Made by {@link fakePortaqor}. Change its members at any time. */
export class FakePortaqor {
  // The portal
  /** ID of the signed-in contact, or null. A test with independent browser sessions can resolve it from the portal cookie. */
  user: string | null | ((call: Call) => string | null) = ada;
  /** Seconds that a token lives. */
  lifetime = 900;
  /** Seconds by which the clock of the server is ahead of the visitor's. */
  skew = 0;
  tokenRequests: URLSearchParams[] = [];
  /** Replaces the answer to a request for a token when it returns something. */
  tokenAnswer: ((form: URLSearchParams) => Answer | undefined | Promise<Answer | undefined>) | undefined;
  tokenDelay = 0;
  /** Milliseconds between two parts of a body that arrives, so that an upload takes time. */
  uploadDelay = 0;
  /** Paths that were asked from the portal. */
  visits: string[] = [];
  /** Further paths of the portal, for browser tests. */
  pages: Record<string, Answer> = {};

  // Portaqor
  /** Every request that has arrived at Portaqor. */
  calls: Call[] = [];
  /** The answer of each operation. Any other operation is `denied`. */
  operations: Record<string, Handler> = {};
  /** State of each job by its ID. {@link updateJob} changes one and tells the pages. */
  jobs = new Map<string, Record<string, unknown>>();
  /** How a new stream starts. */
  onStream: (stream: FakeStream) => void = stream => {
    this.#greeting(stream.call).forEach(({ event, data, id }) => stream.send(event, data, id));
    if (this.#showsJobs(stream.call)) stream.send('shown', { lists: this.#shownLists(stream.call) });
  };
  /** Answers a request for events that must not be a stream, or replaces the stream when it returns something. */
  onPoll: Handler = call => {
    const [ready, ...events] = this.#greeting(call);
    const { shown, ...refused } = ready!.data as { shown?: boolean };
    return { json: { events, position: ready!.id, reset: null, ...refused, ...(shown && { shown: this.#shownLists(call) }) } };
  };
  /** Says whether the page may follow a job or a scope. Everything by default. */
  mayFollow: (topic: { job?: string; scope?: string; key?: string }) => boolean = () => true;
  onOpen: Handler | undefined;
  /** Replaces the default empty notification inbox. */
  onNotifications: Handler | undefined;
  /** Replaces the answer to a read of a job when it returns something. */
  onRead: Handler | undefined;
  /** Replaces the start of a job. */
  onStart: Handler | undefined;
  /** Answers `cancel()` and `sendInput()` of a job. Without it they succeed and change nothing. */
  onAction: Handler | undefined;
  onLookup: Handler | undefined;
  /** Replaces the acceptance of `setPresence`. */
  onPresence: Handler | undefined;
  /** Snapshot of one conversation. The default refuses every request. */
  onConversation: Handler | undefined;
  streams: FakeStream[] = [];
  /** Permission checks of the browser (CORS). */
  preflights = 0;
  /** Tokens that the server refused. */
  refusedTokens = 0;

  readonly #log: { event: LiveEvent; data: Record<string, unknown>; id: string }[] = [];
  /** The entries of {@link showJobs}, by scope and key. */
  readonly #shown = new Map<string, { scope: string; key: string; jobs: FakeShownJob[]; version: number }>();
  readonly #tokens = new Map<string, { ends: number; user: string }>();
  readonly #starts = new Map<string, { input: string; id: string }>();
  readonly #owners = new Map<string, { contact?: string; site: string }>();
  readonly #portal = createServer((request, response) => void this.#handle(request, response, this.#servePortal));
  readonly #api = createServer((request, response) => void this.#handle(request, response, this.#serveApi));

  /** @internal */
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

  /** Address of the fake portal. Its pages can ask it for a token. */
  get portalUrl(): string {
    return address(this.#portal);
  }

  /** The `url` for `createClient`. Every site name is accepted. */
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

  /** Calls to one path of any site: `callsTo('operations/order.read')`. */
  callsTo(path: string): Call[] {
    return this.calls.filter(call => call.path.replace(site, '') === path);
  }

  /**
   * Tells every page that follows it: `publish('changed', { scope: 'order', key })`. A page that is away for a moment gets it afterwards.
   * A `message` arrives at every tab, also of a type that the real server gives to one active tab.
   */
  publish(event: LiveEvent, data: Record<string, unknown> = {}): void {
    const item = { event, data, id: String(this.#log.length + 2) };
    this.#log.push(item);
    for (const stream of this.streams) {
      if (!stream.closed && follows(stream.call, item)) stream.send(event, data, item.id);
    }
  }

  /** Changes a job, raises its version and tells the pages: `updateJob(id, { state: 'succeeded', result })`. */
  updateJob(id: string, change: Record<string, unknown>): void {
    const job = this.jobs.get(id);
    if (!job) throw new Error(`Job ${id} was not started.`);
    Object.assign(job, change, { version: Number(job['version']) + 1 });
    if (!unfinished(job['state'])) job['can'] = { cancel: false };
    // A live event carries less than a read, as on the server.
    const event = Object.fromEntries(['id', 'state', 'version', 'percent', 'step'].flatMap(name => name in job ? [[name, job[name]]] : []));
    const data = job['data'];
    if (data != null) {
      if (Buffer.byteLength(JSON.stringify(data)) > 1024) event['dataOmitted'] = true;
      else event['data'] = data;
    }
    if ((job['can'] as { cancel?: boolean } | undefined)?.cancel === false) event['can'] = { cancel: false };
    this.publish('job', event);
  }

  /** Sets the jobs that a scope shows to everybody who follows it: `showJobs('order', key, [{ id, type: 'export', state: 'running', percent: 40 }])`. */
  showJobs(scope: string, key: string, jobs: FakeShownJob[]): void {
    const id = `${scope}\n${key}`;
    const before = this.#shown.get(id);
    this.#shown.set(id, { scope, key, jobs, version: (before?.version ?? 0) + 1 });
    for (const stream of this.streams) {
      if (stream.closed || !this.#showsJobs(stream.call)) continue;
      // The page still has the types that are gone.
      const types = [...(before?.jobs ?? []), ...jobs].map(({ type }) => type);
      const lists = this.#shownLists(stream.call, types).filter(list => list.scope === scope && list.key === key);
      if (lists.length) stream.send('shown', { lists });
    }
  }

  /** The `tokenProvider` for a client in Node, where no portal page exists. */
  readonly tokenProvider = ({ clientId }: { clientId: string }): Promise<string | null> => {
    if (typeof this.user === 'function') return Promise.reject(new Error('Set user to an ID to use tokenProvider.'));
    return Promise.resolve(this.user && this.token(this.user, new URLSearchParams({ client_id: clientId })));
  };

  /** Lets every token that was given out end now. */
  expireTokens(): void {
    this.#tokens.clear();
  }

  /** A token as the portal gives it, for the `client_id` and `nonce` of the form. */
  token(user: string, form: URLSearchParams, host = new URL(this.portalUrl).host): string {
    const issued = Math.floor(Date.now() / 1000) + this.skew;
    const claims = {
      sub: user,
      iss: host,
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
    this.#tokens.set(token, { user, ends: performance.now() + this.lifetime * 1000 });
    return token;
  }

  /**
   * Answers requests that a browser test catches, so a page can keep its real addresses:
   * `await page.route('https://api.example.com/**', fake.route)`. Requests for neither a token nor Portaqor go on to the next handler.
   *
   * A caught request cannot stream. The first one gets what a stream starts with, and then the page asks every few seconds.
   */
  readonly route = async (route: RouteLike): Promise<void> => {
    const request = route.request();
    const url = new URL(request.url());
    const portal = url.pathname === tokenPath;
    if (!portal && !site.test(url.pathname)) return route.fallback();
    const call = parseCall(request.method(), url, { host: url.host, ...request.headers() }, request.postDataBuffer() ?? new Uint8Array());
    const headers: Record<string, string> = {};
    let answer = await (portal ? this.#servePortal(call) : this.#serveApi(call, headers));
    if (answer === stream) {
      if (JSON.parse(call.body).after) answer = problem(429, 'limited');
      else {
        const shown = this.#showsJobs(call) ? [{ event: 'shown', data: { lists: this.#shownLists(call) }, id: undefined }] : [];
        const events = [...this.#greeting(call), ...shown, { event: 'end', data: { reason: 'time' }, id: undefined }];
        answer = { headers: { 'Content-Type': 'text/event-stream' }, text: events.map(item => frame(item.event, item.data, item.id)).join('') };
      }
    }
    if (answer.hang) return;
    if (answer.drop) return route.abort('connectionreset');
    const { status, body, type } = contentOf(answer);
    await route.fulfill({ status, headers: { ...type, ...headers, ...answer.headers }, body: typeof body === 'string' ? body : Buffer.from(body) });
  };

  /** Whether {@link showJobs} was used for a scope that the page follows. A page then gets lists. */
  #showsJobs({ json }: Call): boolean {
    return !!json?.scopes?.some(({ name, key }: { name: string; key: string }) => this.#shown.has(`${name}\n${key}`) && this.mayFollow({ scope: name, key }));
  }

  #shownLists({ json }: Call, also: string[] = []): { scope: string; key: string; type: string; jobs: object[] }[] {
    return (json?.scopes ?? []).flatMap(({ name, key }: { name: string; key: string }) => {
      const { jobs, version } = this.mayFollow({ scope: name, key }) && this.#shown.get(`${name}\n${key}`) || { jobs: [], version: 0 };
      return [...new Set([...also, ...jobs.map(({ type }) => type)])].map(type =>
        ({ scope: name, key, type, jobs: jobs.filter(job => job.type === type).map(({ type: _, ...job }) => ({ ...job, version })) }));
    });
  }

  /** What a stream or an answer to a question starts with: `ready` and the events that the page has missed. */
  #greeting(call: Call): { event: string; data: unknown; id: string }[] {
    const { jobs = [], scopes = [], after } = call.json ?? {};
    const topics = [...jobs.map((job: string) => ({ job })), ...scopes.map(({ name, key }: { name: string; key: string }) => ({ scope: name, key }))];
    const refused = topics.flatMap((topic, index) => this.mayFollow(topic) ? [] : [index]);
    const missed = after ? this.#log.filter(item => Number(item.id) > Number(after) && follows(call, item)) : [];
    return [{ event: 'ready', data: { refused, ...(this.#showsJobs(call) && { shown: true }) }, id: String(this.#log.length + 1) }, ...missed];
  }

  readonly #handle = async (
    request: IncomingMessage,
    response: ServerResponse,
    serve: (call: Call, headers: Record<string, string>) => Answer | Promise<Answer | typeof stream>,
  ): Promise<void> => {
    try {
      const headers: Record<string, string> = {};
      const call = await readCall(request, this.uploadDelay);
      const answer = await serve(call, headers);
      Object.entries(headers).forEach(([name, value]) => response.setHeader(name, value));
      if (answer === stream) {
        const opened = new FakeStream(call, response);
        this.streams.push(opened);
        this.onStream(opened);
        return;
      }
      if (answer.hang) {
        return;
      }
      if (answer.drop) {
        response.destroy();
        return;
      }
      const { status, body, type } = contentOf(answer);
      response.writeHead(status, { ...type, ...answer.headers }).end(body);
    } catch (error) {
      response.writeHead(500, { 'Content-Type': 'text/plain' }).end(String(error));
    }
  };

  readonly #servePortal = async (call: Call): Promise<Answer> => {
    this.visits.push(call.path);
    if (call.path !== tokenPath) {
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
      text: this.token(user, form, call.headers['host']),
    };
  };

  readonly #serveApi = (call: Call, headers: Record<string, string>): Answer | Promise<Answer | typeof stream> => {
    headers['Vary'] = 'Origin';
    if (call.headers['origin']) {
      headers['Access-Control-Allow-Origin'] = call.headers['origin'];
      headers['Access-Control-Expose-Headers'] = 'Retry-After, Content-Disposition';
    }
    if (call.method === 'OPTIONS') {
      this.preflights++;
      headers['Access-Control-Allow-Methods'] = 'GET, POST';
      headers['Access-Control-Allow-Headers'] =
        'authorization, content-type, idempotency-key, portaqor-client, portaqor-info, portaqor-job-key';
      headers['Access-Control-Max-Age'] = '7200';
      return { status: 204 };
    }
    this.calls.push(call);
    const token = call.headers['authorization']?.replace(/^Bearer /, '');
    if (token !== undefined) {
      const session = this.#tokens.get(token);
      if (!session || session.ends <= performance.now()) {
        this.refusedTokens++;
        return problem(401, 'sign_in');
      }
      call.contact = session.user;
    }
    return this.#dispatch(call, token !== undefined);
  };

  #dispatch(call: Call, signedIn: boolean): Answer | Promise<Answer | typeof stream> {
    const [kind = '', name = '', action] = call.path.replace(site, '').split('/');
    switch (kind) {
      case 'operations':
        return Object.hasOwn(this.operations, name) ? this.operations[name]!(call) : problem(403, 'denied');
      case 'notifications':
        if (call.method !== 'POST' || !signedIn) return problem(403, 'denied');
        return this.onNotifications?.(call) ?? { json: { notifications: [], leaseSeconds: 30 } };
      case 'conversation':
        if (call.method !== 'POST' || !signedIn) return problem(403, 'denied');
        return this.onConversation?.(call) ?? problem(403, 'denied');
      case 'presence': return this.onPresence?.(call) ?? { status: 204 };
      case 'events': return this.#events(call);
      case 'jobs': return this.#job(call, name, action);
      case 'job-starts': return call.method === 'POST' ? this.#lookup(call) : problem(403, 'denied');
      default: return problem(403, 'denied');
    }
  }

  async #events(call: Call): Promise<Answer | typeof stream> {
    const special = await this.onOpen?.(call);
    if (special) {
      return special;
    }
    if (call.headers['accept']?.startsWith('application/json; presence=')) {
      return this.onPoll(call);
    }
    return stream;
  }

  async #readJob(call: Call, name: string): Promise<Answer> {
    const special = await this.onRead?.(call);
    if (special) {
      return special;
    }
    if (!name) {
      const items = [...this.jobs].reverse().filter(([id, job]) => {
        const owner = this.#owners.get(id);
        return (!owner || (owner.contact === call.contact && owner.site === call.path)) && matches(job, call.query);
      }).slice(0, 50).map(([, job]) => job);
      return { json: { items } };
    }
    const job = this.jobs.get(name);
    return job ? { json: job } : problem(403, 'denied');
  }

  #lookup(call: Call): Answer | Promise<Answer> {
    if (this.onLookup) return this.onLookup(call);
    const id = this.#starts.get(requestKey(call, call.path.replace(/\/job-starts\/([^/]+)$/, '/jobs/$1')))?.id;
    return id ? { json: { id } } : { status: 204 };
  }

  #startJob(call: Call, name: string): Answer | Promise<Answer> {
    if (this.onStart) return this.onStart(call);
    const key = requestKey(call);
    const input = requestInput(call);
    const previous = this.#starts.get(key);
    if (previous) return previous.input === input ? { status: 202, json: { id: previous.id } } : problem(422, 'key_reused');
    const id = randomUUID();
    this.#starts.set(key, { id, input });
    this.#owners.set(id, { site: call.path.slice(0, -name.length - 1), ...(call.contact && { contact: call.contact }) });
    this.jobs.set(id, { id, type: name, state: 'queued', version: 1, can: { cancel: true } });
    return { status: 202, json: { id } };
  }

  #job(call: Call, name: string, action?: string): Answer | Promise<Answer> {
    if (call.method === 'GET') return this.#readJob(call, name);
    if (action === undefined) return this.#startJob(call, name);
    if (this.onAction) return this.onAction(call);
    const job = this.jobs.get(name);
    if (action === 'cancel' && job && unfinished(job['state']) && (job['can'] as { cancel?: boolean })?.cancel === false) {
      return problem(409, 'conflict', { reason: 'too_late' });
    }
    return { status: 202, json: {} };
  }
}

function frame(event: string, data: unknown, id?: string): string {
  const prefix = id === undefined ? '' : `id: ${id}\n`;
  return `${prefix}event: ${event}\ndata: ${JSON.stringify(data)}\n\n`;
}

function unfinished(state: unknown): boolean {
  return state === 'queued' || state === 'running' || state === 'waiting';
}

/** The filters of `client.jobs()`. */
function matches({ type, state, record }: Record<string, any>, query: Record<string, string>): boolean {
  return (!query['type'] || type === query['type'])
    && (!query['record'] || `${record?.table}:${record?.id}` === query['record'])
    && (query['unfinished'] !== 'true' || unfinished(state));
}

/** The server tells a page only what it follows. Contact messages and broadcasts have no scope. */
function follows({ json }: Call, { event, data }: { event: LiveEvent; data: Record<string, unknown> }): boolean {
  if (event === 'job') return !!json?.jobs?.includes(data['id']);
  if (event === 'notice') return !!json?.notices;
  if (event === 'message' && data['scope'] === undefined) return true;
  return !!json?.scopes?.some((scope: { name: string; key: string }) => scope.name === data['scope'] && scope.key === data['key']);
}

function contentOf({ status = 200, json, text = '', bytes }: Answer): { status: number; body: string | Uint8Array; type: Record<string, string> } {
  if (bytes) return { status, body: bytes, type: { 'Content-Type': 'application/octet-stream' } };
  return { status, body: json === undefined ? text : JSON.stringify(json), type: { 'Content-Type': 'application/json' } };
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
  return parseCall(request.method ?? '', new URL(request.url ?? '', 'http://localhost'), request.headers as Call['headers'], Buffer.concat(chunks));
}

function parseCall(method: string, { pathname: path, searchParams }: URL, headers: Call['headers'], content: Uint8Array): Call {
  const body = Buffer.from(content).toString('utf8');
  const parts = [...body.matchAll(/Content-Disposition: form-data; name="([^"]*)"/g)].map(match => match[1] ?? '');
  const json = parts.length > 0 ? /application\/json\r\n\r\n([^]*?)\r\n--/.exec(body)?.[1] : body;
  const input = json && (parts.length || headers['content-type']?.includes('json') || json.startsWith('{')) ? JSON.parse(json) : undefined;
  const call = { method, path, query: Object.fromEntries(searchParams), headers, body, json: input, parts };
  if (parts.length) {
    // Multipart boundaries change on every attempt. Keep the bytes of each part, including binary file data.
    const bytes = Buffer.from(content.buffer, content.byteOffset, content.byteLength);
    const boundary = bytes.subarray(0, bytes.indexOf('\r\n'));
    const hash = createHash('sha384');
    if (boundary.length) {
      let start = boundary.length;
      for (let end = bytes.indexOf(boundary, start); end >= 0; end = bytes.indexOf(boundary, start)) {
        hash.update(bytes.subarray(start, end));
        start = end + boundary.length;
      }
    }
    uploads.set(call, hash.digest('base64'));
  }
  return call;
}
