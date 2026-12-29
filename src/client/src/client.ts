import type { ContractShape, Download, OpenJob, QueueWrite, ResumeJob, Run, StartJob } from './contract.ts';
import { codeOf, invalid, isPassing, PortaqorError } from './errors.ts';
import { readFile } from './files.ts';
import { isJobState, Job } from './job.ts';
import { Live, type LivePolicy } from './live.ts';
import { mount } from './mount.ts';
import { Notifications } from './notifications.ts';
import { Pace } from './pace.ts';
import { hasPage, PageWatch } from './page.ts';
import { Queue, queueName } from './queue.ts';
import { SavedJobs } from './saved.ts';
import { TabData } from './store.ts';
import { sessionKey, Tabs } from './tabs.ts';
import { orAborted, times } from './time.ts';
import { TokenSource } from './token.ts';
import { encodeInput, newKey, readRecord, readResult, Transport, type Read, type Request } from './transport.ts';
import type {
  CallOptions,
  ClientOptions,
  FollowHandlers,
  Following,
  JobOptions,
  JobsOptions,
  JobState,
  MountOptions,
  QueueOptions,
  ResumeOptions,
  Scope,
  TabStorage,
  TabStore,
  Topics,
  View,
  WorkOptions,
} from './types.ts';

/** Events of a {@link Client}, for `addEventListener`. They carry no data. */
export interface ClientEvents {
  /** Nobody is signed in to the portal any more, or yet. Running calls have ended with `sign_in`. */
  signedout: Event;
  /** Somebody else has signed in. The page shows data of the previous user: reload it. */
  otheruser: Event;
  /** No input for the configured interval (30 minutes by default). Live updates pause so that the portal session can end. */
  idle: Event;
  /** Input after `idle`. Live updates continue. */
  active: Event;
}

/**
 * Calls the operations and jobs of one site and receives live updates. Create it once for each page.
 *
 * `createClient<Contract>(...)` with the contract file of the host gives the names, inputs, results and messages their types.
 */
export interface Client<TContract = {}> extends EventTarget {
  /** For the type checker only. It never has a value. */
  readonly contract?: TContract;

  addEventListener<K extends keyof ClientEvents>(
    type: K,
    listener: (event: ClientEvents[K]) => void,
    options?: boolean | AddEventListenerOptions,
  ): void;
  addEventListener(type: string, listener: EventListenerOrEventListenerObject | null, options?: boolean | AddEventListenerOptions): void;

  /**
   * Runs an operation and returns its result.
   *
   * The result is undefined in one rare case: an earlier attempt of the same call has done the work, but its result was
   * too large to keep or belonged to a deleted record. Read the current state again.
   */
  readonly run: Run<TContract>;

  /**
   * Runs an operation that must not be lost when the page is left. The write is kept in `queueStorage` (by default `jobStorage`) for the signed-in user, sent now and,
   * if this page does not get an answer, by the next page of the same user in this tab. The work is done once.
   *
   * The promise resolves when the write is kept, which is before it is done. `onQueueResult` tells the end. Do not queue a write whose
   * failure the user has to correct on this page.
   */
  readonly queue: QueueWrite<TContract>;

  /** True while a call with a file runs, also while it is repeated. Warn in `beforeunload` when the user would lose it. */
  readonly uploading: boolean;

  /** Runs an operation that returns a file. Give the result to {@link saveFile}. */
  readonly download: Download<TContract>;

  /**
   * Starts a job. When the server allows one at a time and the user may see the one that runs already, that one is
   * returned, with {@link Job.existing}. A visitor who is not signed in gets a job with a key, which opens only this job.
   */
  readonly startJob: StartJob<TContract>;

  /**
   * Reopen a named job in the same site and session. A pending start is only looked up, never repeated. By default sends nothing when the
   * name has no job. Returns undefined then, and after `onPending` when the start is still unresolved. With `wait` it asks again
   * until the start is confirmed.
   */
  readonly resumeJob: ResumeJob<TContract>;

  /**
   * Names of the jobs that this tab remembers, also of starts that are not confirmed. Sends nothing, so before the first call the
   * names can be those of an earlier user of the tab unless `hideJobNamesUntilSignIn` is set. `resumeJob` gives nobody a job of somebody else.
   */
  rememberedJobs(): string[];

  /** Forget a named job without cancelling it. Pass the handle to protect a newer job in the same slot. */
  forgetJob(name: string, job?: Job<any, any, any>): void;

  /**
   * Keep a value of the page in this tab, for the signed-in user only. Another user never gets it, and it is removed
   * at sign-out. Uses `jobStorage` unless you pass a storage, for example `() => sessionStorage`.
   */
  tabStore<T = unknown>(name: string, storage?: (() => TabStorage) | undefined): TabStore<T>;

  /** A job that was started before. A visitor's job needs the key that {@link Client.startJob} returned with it. */
  readonly job: OpenJob<TContract>;

  /**
   * The user's own jobs on this site: unfinished ones and those of the last 24 hours, newest first, at most 50. `type`, `record` and `unfinished`
   * leave out the others, so a page that opens again finds the job of its record.
   */
  jobs(options?: JobsOptions<TContract>): Promise<JobState[]>;

  /** Calls the handlers whenever something that is followed changes. All calls of one page share one connection. */
  follow(topics: Topics<TContract>, handlers: FollowHandlers<TContract>): Following;

  /** Follow a page or component, keep its data current and cancel its work on unmount. */
  mount<T = unknown, const TScopes extends Topics<TContract>['scopes'] = Topics<TContract>['scopes']>(
    topics: Topics<TContract> & { scopes?: TScopes }, options: MountOptions<T, TContract>,
  ): View<TContract, TScopes>;

  /** End this client's session and forget saved jobs. The host still signs the user out. */
  endSession(): void;

  /** Ends every call and subscription and removes all listeners. The client cannot be used afterwards. */
  close(): void;
}

/** @internal The one implementation. Contracts exist only for the type checker. */
export class PortaqorClient extends EventTarget {
  readonly #visitor: boolean;
  readonly #saved: SavedJobs;
  readonly #data: TabData | undefined;
  readonly #storage: ClientOptions['jobStorage'];
  readonly #queueStorage: ClientOptions['jobStorage'];
  readonly #hideNames: boolean;
  readonly #jobKeepsActive: boolean;
  readonly #policy: LivePolicy;
  readonly #tokens: TokenSource | undefined;
  readonly #transport: Transport;
  readonly #page: PageWatch;
  readonly #pace = new Pace();
  readonly #tabs: Tabs | undefined;
  /** One connection for the signed-in user (`''`) and one per active visitor job and key. */
  readonly #lives = new Map<string, Live>();
  readonly #queue: Queue | undefined;
  #notifications: Notifications | undefined;
  #idle = false;
  #endingSession = false;
  /** Set once the client can never be used again. */
  #ended: PortaqorError | undefined;

  /** @internal */
  constructor(options: ClientOptions) {
    super();
    const { clientId, tokenProvider, sessionScope, shareUserId = true, liveTransport, queueStorage = options.jobStorage } = options;
    if ([options.frameInput, options.presenceDetails, options.keepPresenceWhenHidden, options.jobKeepsActive, options.retry, options.hideJobNamesUntilSignIn,
      shareUserId].some(value => value !== undefined && typeof value !== 'boolean') ||
      (queueStorage !== undefined && queueStorage !== false && typeof queueStorage !== 'function') ||
      (liveTransport !== undefined && !['auto', 'poll', 'stream'].includes(liveTransport))) throw invalid('Invalid client options.');
    seconds(options.idleAfter, 0.001);
    seconds(options.hiddenAfter, 0);
    this.#policy = {
      liveTransport, presenceDetails: options.presenceDetails,
      pollInterval: seconds(options.pollInterval, 3, 10),
      hiddenPollInterval: seconds(options.hiddenPollInterval, options.pollInterval ?? 5, 60),
    };
    this.#hideNames = options.hideJobNamesUntilSignIn ?? false;
    this.#jobKeepsActive = options.jobKeepsActive ?? true;
    this.#queueStorage = queueStorage || undefined;
    if (clientId !== undefined && (typeof clientId !== 'string' || !clientId.trim())) {
      throw invalid('Invalid client ID.');
    }
    if (sessionScope !== undefined && (typeof sessionScope !== 'string' || !sessionScope.trim())) {
      throw invalid('Invalid session scope.');
    }
    if (tokenProvider !== undefined && (!clientId || typeof tokenProvider !== 'function')) {
      throw invalid('Token provider without client ID.');
    }
    const base = baseAddress(options);
    const information = informationHeader(options.information);
    this.#visitor = clientId === undefined;
    this.#saved = new SavedJobs(base, options);
    this.#storage = options.jobStorage;
    if (clientId !== undefined) {
      this.#data = new TabData(sessionKey('portaqor.tab', base, options), async () => {
        if (this.#ended) throw this.#ended;
        await this.#tokens!.get(times.tokenForCall);
        if (this.#ended) throw this.#ended;
        return this.#saved.owner!;
      }, this.#storage);
      this.#tokens = new TokenSource(clientId, {
        mayRenew: () => this.#mayRenew(),
        turn: signal => this.#pace.turn('token', signal),
        // The answer to the last token request can arrive after `close`.
        known: async user => {
          if (!this.#ended) {
            this.#saved.owner = user;
            this.#tabs?.announce(shareUserId ? user : null);
            // A page can queue and leave synchronously as soon as the first call returns.
            if (this.#storage || this.#queueStorage) await this.#data!.prepare(user).catch(() => undefined);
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
        this.#wakeQueue();
      },
      hidden: () => this.#lives.forEach(live => live.interrupt()),
      returned: stale => {
        // The user may have signed out in another tab meanwhile.
        this.#tokens?.check(stale ? 0 : times.tokenOnReturn);
        this.#lives.forEach(live => live.wake(stale));
        this.#wakeQueue();
      },
    }, options);
    if (this.#data && this.#queueStorage) {
      this.#queue = new Queue({
        send: ({ name, input }, key, checkExpiry) => this.#call(
          { path: `/operations/${checkName(name)}`, json: encodeInput(input), key, checkExpiry }, {}, readResult),
        rest: (milliseconds, signal) => this.#transport.rest(milliseconds, signal),
        hidden: () => this.#page.hidden > 0,
      }, this.#data.store(queueName, this.#queueStorage), options.onQueueResult);
      // The page can still add its listeners before anything is sent.
      queueMicrotask(() => this.#wakeQueue());
    }
  }

  #wakeQueue(): void {
    if (!this.#ended && this.#queue && this.#data!.has(queueName, this.#queueStorage!)) this.#queue.wake();
  }

  async run<TResult = unknown>(name: string, input?: unknown, options: WorkOptions = {}): Promise<TResult | undefined> {
    const result = await this.#work(`/operations/${checkName(name)}`, input, options, readResult);
    return result as TResult | undefined;
  }

  async queue(name: string, input?: unknown, { expiresIn = 600 }: QueueOptions = {}): Promise<void> {
    if (this.#ended) throw this.#ended;
    checkName(name);
    // What the page changes later is not part of the write.
    const copy = JSON.parse(encodeInput(input ?? {}));
    if (!this.#queue) throw invalid('Queue without storage or client ID.');
    return this.#queue.add(name, copy, expiresIn);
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
    const save = remember === undefined ? undefined : this.#saved.starting(remember, key ? { type, key } : undefined);
    let refused: (() => void) | undefined;
    if (save && this.#storage) request.sending = key => {
      refused = save(undefined, { type, key });
    };
    let job: Job<TResult> | undefined;
    try {
      job = await this.#call(request, limits, async (response, key) => {
        const { id, existing } = await readRecord(response);
        return this.#job<TResult>(String(id), this.#visitor ? key : undefined, undefined, existing === true);
      });
      return job;
    } catch (error) {
      // A caller can still look up a lost answer on this page without enabling tab storage.
      if (!this.#storage && request.uncertain && request.key && !limits.signal?.aborted) save?.(undefined, { type, key: request.key });
      if (!request.uncertain && !limits.signal?.aborted && error instanceof PortaqorError &&
          (error.code === 'conflict' || [400, 401, 403, 413, 415, 422, 429].includes(error.status))) {
        refused?.();
      }
      throw error;
    } finally {
      save?.(job);
    }
  }

  async resumeJob<TResult = unknown>(name: string, options: ResumeOptions | (() => void) = {}): Promise<Job<TResult> | undefined> {
    let { wait, signal, onPending }: ResumeOptions = typeof options === 'function' ? { onPending: options } : options;
    for (let delay = times.resume; ; delay = Math.min(delay * 2, times.resumeMost)) {
      if (this.#ended) throw this.#ended;
      signal?.throwIfAborted();
      if (!this.#privateNames() && !this.#saved.names().includes(name)) return undefined;
      let pause = delay;
      try {
        const token = this.#tokens?.get(times.tokenForCall);
        await (signal && token ? orAborted(token, signal) : token);
        if (this.#ended) throw this.#ended;
        const start = this.#saved.get(name)?.start;
        if (start) await this.#lookUp(name, start, signal);
        const handle = this.#saved.get(name);
        if (!handle?.start) return handle?.id ? this.job<TResult>(handle.id, handle.key).rememberedAs(name) : undefined;
        onPending?.();
        onPending = undefined;
        if (!wait) return undefined;
      } catch (error) {
        if (!wait || signal?.aborted || !isPassing(error)) throw error;
        pause = Math.max(delay, (error.retryAfter ?? 0) * 1000);
      }
      await this.#transport.rest(pause, signal);
    }
  }

  async #lookUp(name: string, start: { type: string; key: string }, signal: AbortSignal | undefined): Promise<void> {
    const { type, key } = start;
    const jobKey = this.#visitor ? key : undefined;
    try {
      const request = { path: `/job-starts/${checkName(type)}`, json: '{}', key, jobKey };
      const id = await this.#call(request, { signal }, async response =>
        response.status === 204 ? undefined : String((await readRecord(response))['id']));
      if (id === undefined) return;
      this.#saved.resolved(name, start, this.job(id, jobKey));
      this.#transport.recovered(type, key);
    } catch (error) {
      if (codeOf(error) === 'denied') this.#saved.resolved(name, start);
      throw error;
    }
  }

  #privateNames(): boolean {
    return this.#hideNames && !!this.#tokens && !this.#tokens.signedIn;
  }

  rememberedJobs(): string[] {
    return this.#ended || this.#privateNames() ? [] : this.#saved.names();
  }

  forgetJob(name: string, job?: Job<any, any, any>): void {
    if (!this.#ended) this.#saved.forget(name, job);
  }

  tabStore<T = unknown>(name: string, storage: (() => TabStorage) | undefined = this.#storage): TabStore<T> {
    if (!this.#data || !storage || typeof name !== 'string') {
      throw invalid('Tab store without name, storage or client ID.');
    }
    return this.#data.store(name, storage);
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
    const { items } = await this.#call({ path: `/jobs${query.size ? `?${query}` : ''}` }, options, readRecord);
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
    const types = topics.notifications ?? [];
    if (!Array.isArray(types) || (types.length && typeof handlers.onMessage !== 'function')) {
      throw invalid('Notifications without types or onMessage.');
    }
    const notifications = [...new Set(types.map(checkName))];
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

  mount<T = unknown>(topics: Topics, options: MountOptions<T>): View {
    return mount(this, topics, options);
  }

  /** @internal Pass a key explicitly so the transport need not remember the text of an unanswered call. */
  async conversation(body: unknown, signal: AbortSignal, automatic: boolean, summary = false): Promise<Record<string, unknown>> {
    const path = summary ? '/conversation/unread' : '/conversation';
    if (automatic) {
      await this.#pace.turn(path, signal);
      if (this.#page.idle || this.#page.hidden) throw new PortaqorError('idle', 'The view is paused.');
    }
    const defer = (seconds: number) => this.#pace.defer(path, seconds);
    return this.#call({ path, key: newKey(), json: encodeInput(body), defer }, { signal }, readRecord);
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
        subscribe: (...args) => {
          (this.#notifications ??= new Notifications(this.#transport, this.#pace)).subscribe(...args);
        },
        notify: () => { if (!visitor) this.#notifications?.notify(); },
        pause: () => { if (!visitor) this.#notifications?.pause(); },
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
    this.#saved.clear(signedOut);
    this.#data?.clear(signedOut);
    // Signing out already discarded the token. Only a permanent end cancels the shared renewal.
    if (this.#ended) this.#tokens?.close(error);
    this.#notifications?.close();
    this.#notifications = undefined;
    this.#transport.stop(error);
    // Taken out first: what a page follows from its `onEnd` gets a connection of its own.
    const lives = [...this.#lives.values()];
    this.#lives.clear();
    lives.forEach(live => live.end(error));
  }
}

/**
 * Creates the client of a page. Nothing is sent before the first call, unless a queued write of an earlier page waits in `jobStorage`. Give the
 * contract of the host as the type if you have its file: `createClient<Contract>({ ... })`.
 */
export function createClient<TContract extends ContractShape = {}>(options: ClientOptions): Client<TContract> {
  const client: Client = new PortaqorClient(options);
  return client as unknown as Client<TContract>;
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

/** Names become part of the address, so nothing else than a registered form may get there. */
function checkName(name: string): string {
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
    char => `\\u${char.charCodeAt(0).toString(16).padStart(4, '0')}`,
  );
  if (header.length > 2048) {
    throw invalid('Information exceeds 2 KB.');
  }
  return header;
}
