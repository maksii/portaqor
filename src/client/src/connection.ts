import { invalid, PortaqorError } from './errors.ts';
import { readFile } from './files.ts';
import { isJobState, Job } from './job.ts';
import { Live, type LiveHost, type LivePolicy } from './live.ts';
import { Pace } from './pace.ts';
import { hasPage, PageWatch } from './page.ts';
import { Tabs } from './tabs.ts';
import { times } from './time.ts';
import { TokenSource } from './token.ts';
import { encodeInput, readRecord, readResult, Transport, type Read, type Request } from './transport.ts';
import type { CallOptions, ClientOptions, FollowHandlers, Following, JobOptions, JobsOptions, JobState, Scope, Topics, WorkOptions } from './types.ts';

/** @internal Available only to the full implementation. Keep the token and request functions off the public client. */
export interface Connection {
  base: string;
  transport: Transport;
  tokens: TokenSource | undefined;
  page: PageWatch;
  pace: Pace;
  ended(): PortaqorError | undefined;
  call<T>(request: Request, limits: CallOptions, read: Read<T>): Promise<T>;
}

/** @internal Full-client features share this session and its single live connection. */
export interface Extensions extends Pick<LiveHost, 'subscribe' | 'notify' | 'pause'> {
  known?(user: string): Promise<void>;
  wake?(): void;
  clear?(signedOut: boolean): void;
  remember?<T>(name: string, type: string, request: Request, signal: AbortSignal | undefined, send: () => Promise<Job<T>>): Promise<Job<T>>;
}

/** @internal Shared by both entry points. */
export class BaseClient extends EventTarget {
  readonly #extra: Extensions | undefined;
  readonly #visitor: boolean;
  readonly #jobKeepsActive: boolean;
  readonly #policy: LivePolicy;
  readonly #tokens: TokenSource | undefined;
  readonly #transport: Transport;
  readonly #page: PageWatch;
  readonly #pace = new Pace();
  readonly #tabs: Tabs | undefined;
  /** One connection for the signed-in user (`''`) and one per active visitor job and key. */
  readonly #lives = new Map<string, Live>();
  #idle = false;
  #endingSession = false;
  /** Set once the client can never be used again. */
  #ended: PortaqorError | undefined;

  /** @internal */
  constructor(options: ClientOptions, extend?: (connection: Connection) => Extensions) {
    super();
    const { clientId, tokenProvider, shareUserId = true } = options;
    this.#policy = livePolicy(options);
    this.#jobKeepsActive = options.jobKeepsActive ?? true;
    validateIdentity(options);
    const base = baseAddress(options);
    const information = informationHeader(options.information);
    this.#visitor = clientId === undefined;
    if (clientId !== undefined) {
      this.#tokens = new TokenSource(clientId, {
        mayRenew: () => this.#mayRenew(),
        turn: signal => this.#pace.turn('token', signal),
        // The answer to the last token request can arrive after `close`.
        known: async user => {
          if (!this.#ended) {
            this.#tabs?.announce(shareUserId ? user : null);
            await this.#extra?.known?.(user);
          }
        },
        lost: (error, notify) => this.#lose(error, false, notify),
      }, tokenProvider);
      if (hasPage()) this.#tabs = new Tabs(base, options, user => {
        if (this.#tokens?.compare(user)) this.#lives.get('')?.wake(true);
      });
    }
    this.#transport = new Transport(base, information, this.#tokens, options.retry);
    this.#page = new PageWatch({
      active: () => {
        if (this.#idle) {
          this.#idle = false;
          this.dispatchEvent(new Event('active'));
        }
        this.#lives.forEach(live => live.wake());
        this.#extra?.wake?.();
      },
      hidden: () => this.#lives.forEach(live => live.interrupt()),
      returned: stale => {
        // The user may have signed out in another tab meanwhile.
        this.#tokens?.check(stale ? 0 : times.tokenOnReturn);
        this.#lives.forEach(live => live.wake(stale));
        this.#extra?.wake?.();
      },
    }, options);
    this.#extra = extend?.({
      base, transport: this.#transport, tokens: this.#tokens, page: this.#page, pace: this.#pace,
      ended: () => this.#ended, call: (request, limits, read) => this.#call(request, limits, read),
    });
  }

  async run<TResult = unknown>(name: string, input?: unknown, options: WorkOptions = {}): Promise<TResult | undefined> {
    const result = await this.#work(`/operations/${checkName(name)}`, input, options, readResult);
    return result as TResult | undefined;
  }

  get uploading(): boolean {
    return this.#transport.uploads > 0;
  }

  async download(name: string, input?: unknown, options: CallOptions = {}): Promise<File> {
    return this.#work(`/operations/${checkName(name)}`, input, options, readFile, '*/*');
  }

  async startJob<TResult = unknown>(type: string, input?: unknown, options: JobOptions = {}): Promise<Job<TResult>> {
    const { remember, key, file, ...limits } = options;
    if (this.#ended) throw this.#ended;
    limits.signal?.throwIfAborted();
    this.#transport.validateKey(key);
    const request: Request = { path: `/jobs/${checkName(type)}`, json: encodeInput(input ?? {}), key, file };
    const send = () => this.#call(request, limits, async (response, key) => {
      const { id, existing } = await readRecord(response);
      return this.#job<TResult>(String(id), this.#visitor ? key : undefined, undefined, existing === true);
    });
    if (remember === undefined) return send();
    if (!this.#extra?.remember) throw invalid('Remembering a job requires the full client.');
    return this.#extra.remember(remember, type, request, limits.signal, send);
  }

  job<TResult = unknown>(id: string, key?: string): Job<TResult> {
    return this.#job(id, key);
  }

  #job<TResult>(id: string, key: string | undefined, defer?: Request['defer'], existing?: boolean): Job<TResult> {
    return new Job(this, (request, limits, read) =>
      this.#call(defer ? { ...request, defer } : request, limits, read), id, key, existing);
  }

  async jobs({ type, record, unfinished, ...options }: JobsOptions = {}): Promise<JobState[]> {
    const query = new URLSearchParams();
    if (type !== undefined) query.set('type', checkName(type));
    if (record) query.set('record', `${record.table}:${String(record.id).toLowerCase()}`);
    if (unfinished) query.set('unfinished', 'true');
    const path = query.size ? `/jobs?${query}` : '/jobs';
    const { items } = await this.#call({ path }, options, readRecord);
    if (!Array.isArray(items) || !items.every(isJobState)) {
      throw new PortaqorError('failed', 'Unexpected jobs.');
    }
    return items;
  }

  follow(topics: Topics, handlers: FollowHandlers): Following {
    if (this.#ended) {
      throw this.#ended;
    }
    const jobs = (topics.jobs ?? []).map(job => (typeof job === 'string' ? this.job(job) : job));
    if (jobs.some(job => !(job instanceof Job) || !job.belongsTo(this))) {
      throw invalid('Job of another client.');
    }
    const scopes = (topics.scopes ?? []).map(({ name, key }): Scope => ({ name: checkName(name), key: String(key) }));
    const visitorJob = jobs.find(job => job.key !== undefined);
    const key = visitorJob?.key;
    const notifications = this.#notificationNames(topics.notifications ?? [], handlers);
    const messages = topics.messages === true || notifications.length > 0;
    if (jobs.length + scopes.length === 0 && !messages) {
      throw invalid('Nothing to follow.');
    }
    if ((key !== undefined || this.#visitor) && (key === undefined || jobs.length > 1 || scopes.length > 0 || messages)) {
      throw invalid('Visitors follow one job with its key.');
    }
    const { presenceDetails = true } = topics;
    if (typeof presenceDetails !== 'boolean') throw invalid('Invalid presence setting.');
    return this.#live(visitorJob).follow(jobs.map(job => job.id), scopes, handlers, messages, notifications, presenceDetails);
  }

  #notificationNames(types: readonly string[], handlers: FollowHandlers): string[] {
    if (!Array.isArray(types) || (types.length && (!this.#extra || typeof handlers.onMessage !== 'function'))) {
      throw invalid('Notifications without types or onMessage.');
    }
    return [...new Set(types.map(checkName))];
  }

  endSession(): void {
    this.#lose(new PortaqorError('sign_in', 'Session ended.', { status: 401 }), true);
  }

  close(): void {
    this.#ended ??= new PortaqorError('closed', 'Client closed.');
    this.#stop(this.#ended);
    this.#page.close();
    this.#tabs?.close();
  }

  #live(visitor: Job | undefined): Live {
    const key = visitor?.key;
    const name = visitor ? `${visitor.id}\n${key}` : '';
    let live = this.#lives.get(name);
    if (!live) {
      // Pace can outlive a subscription. Never put a visitor's key in it.
      const line = `events ${visitor?.id ?? ''}`;
      live = new Live({
        prepare: async signal => {
          await this.#pace.turn(line, signal);
          return key === undefined ? this.#tokens?.get(times.tokenForStream) : undefined;
        },
        ended: () => this.#pace.ended(line),
        accepted: () => this.#pace.accepted(line),
        defer: seconds => this.#pace.defer(line, seconds),
        unused: () => {
          if (key !== undefined && this.#lives.get(name) === live) this.#lives.delete(name);
        },
        open: (json, accept, signal) =>
          this.#transport.send({ path: '/events', json, accept, jobKey: key }, signal),
        readJob: async (id, signal) => {
          const jobLine = `job ${id}`;
          await this.#pace.turn(jobLine, signal);
          return this.#job(id, key, seconds => this.#pace.defer(jobLine, seconds)).state({ signal });
        },
        subscribe: (...args) => this.#extra?.subscribe?.(...args),
        notify: () => { if (!visitor) this.#extra?.notify?.(); },
        pause: () => { if (!visitor) this.#extra?.pause?.(); },
        hidden: () => this.#page.hidden,
        turnPresence: signal => this.#pace.turn('presence', signal),
        sendPresence: (json, signal) => this.#transport.call({ path: '/presence', json }, { signal }, readResult),
      }, this.#policy);
      this.#lives.set(name, live);
    }
    return live;
  }

  #work<T>(
    path: string,
    input: unknown,
    { file, key, ...limits }: WorkOptions,
    read: Read<T>,
    accept?: string,
  ): Promise<T> {
    return this.#call({ path, json: encodeInput(input ?? {}), file, key, accept }, limits, read);
  }

  async #call<T>(request: Request, limits: CallOptions, read: Read<T>): Promise<T> {
    if (this.#ended) {
      throw this.#ended;
    }
    return this.#transport.call(request, limits, read);
  }

  #mayRenew(): boolean {
    if (!this.#page.idle || (this.#jobKeepsActive && [...this.#lives.values()].some(live => live.busy))) {
      return true;
    }
    if (!this.#idle) {
      this.#idle = true;
      this.dispatchEvent(new Event('idle'));
    }
    return false;
  }

  /** The user has gone. Everything that belongs to the user stops, before the page can show it to the next one. */
  #lose(error: PortaqorError, permanent = false, notify = true): void {
    if (this.#ended) {
      return;
    }
    const other = error.code === 'other_user';
    if (other || permanent) {
      this.#ended = error;
    }
    // A sign-out handler may call endSession itself to make this client permanently unusable.
    if (this.#endingSession) {
      this.close();
      return;
    }
    this.#endingSession = true;
    // Queue the cross-tab check before an onEnd handler can close the channel.
    if (notify) this.#tabs?.announce(null);
    this.#stop(error);
    this.dispatchEvent(new Event(other ? 'otheruser' : 'signedout'));
    this.#endingSession = false;
    if (this.#ended) {
      this.#page.close();
      this.#tabs?.close();
    }
  }

  #stop(error: PortaqorError): void {
    const signedOut = error.code === 'sign_in' || error.code === 'other_user';
    this.#extra?.clear?.(signedOut);
    // Signing out already discarded the token. Only a permanent end cancels the shared renewal.
    if (this.#ended) this.#tokens?.close(error);
    this.#transport.stop(error);
    // Taken out first: what a page follows from its `onEnd` gets a connection of its own.
    const lives = [...this.#lives.values()];
    this.#lives.clear();
    lives.forEach(live => live.end(error));
  }
}

function livePolicy(options: ClientOptions): LivePolicy {
  const { shareUserId, liveTransport } = options;
  const flags = [options.frameInput, options.presenceDetails, options.keepPresenceWhenHidden, options.jobKeepsActive, options.retry, shareUserId];
  if (flags.some(value => value !== undefined && typeof value !== 'boolean') ||
      (liveTransport !== undefined && !['auto', 'poll', 'stream'].includes(liveTransport))) throw invalid('Invalid client options.');
  seconds(options.idleAfter, 0.001);
  seconds(options.hiddenAfter, 0);
  return {
    liveTransport, presenceDetails: options.presenceDetails,
    pollInterval: seconds(options.pollInterval, 3, 10),
    hiddenPollInterval: seconds(options.hiddenPollInterval, options.pollInterval ?? 5, 60),
  };
}

function validateIdentity({ clientId, sessionScope, tokenProvider }: ClientOptions): void {
  if (clientId !== undefined && (typeof clientId !== 'string' || !clientId.trim())) {
    throw invalid('Invalid client ID.');
  }
  if (sessionScope !== undefined && (typeof sessionScope !== 'string' || !sessionScope.trim())) {
    throw invalid('Invalid session scope.');
  }
  if (tokenProvider !== undefined && (!clientId || typeof tokenProvider !== 'function')) {
    throw invalid('Token provider without client ID.');
  }
}

function seconds(value: number | undefined, min: number, max = 2_147_483): number | undefined {
  if (value === undefined) return;
  if (!Number.isFinite(value) || value < min || value > max) throw invalid('Invalid interval.');
  return value * 1000;
}

function baseAddress({ url, site }: ClientOptions): string {
  const { origin, pathname } = new URL(url);
  return `${origin}${pathname.replace(/\/+$/, '')}/v1/${checkName(site)}`;
}

/** @internal Names become part of the address, so nothing else than a registered form may get there. */
export function checkName(name: string): string {
  if (typeof name !== 'string' || !/^[a-z0-9][a-z0-9.-]{0,62}$/.test(name)) {
    throw invalid('Invalid name.');
  }
  return name;
}

/** Headers carry ASCII only, so every other character is written as a JSON escape. */
function informationHeader(information: ClientOptions['information']): string | undefined {
  if (information === undefined) {
    return undefined;
  }
  const header = JSON.stringify(information).replace(
    /[^\x20-\x7e]/g,
    char => String.raw`\u${char.charCodeAt(0).toString(16).padStart(4, '0')}`,
  );
  if (header.length > 2048) {
    throw invalid('Information exceeds 2 KB.');
  }
  return header;
}
