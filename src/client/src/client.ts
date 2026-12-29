import { PortaqorError } from './errors.ts';
import { readFile } from './files.ts';
import { isJobState, Job } from './job.ts';
import { Live } from './live.ts';
import { mount } from './mount.ts';
import { Notifications } from './notifications.ts';
import { Pace } from './pace.ts';
import { PageWatch } from './page.ts';
import { SavedJobs } from './saved.ts';
import { TabData } from './store.ts';
import { sessionKey, Tabs } from './tabs.ts';
import { times } from './time.ts';
import { TokenSource } from './token.ts';
import { encodeInput, readRecord, readResult, Transport, type Read, type Request } from './transport.ts';
import type {
  CallOptions,
  ClientOptions,
  FollowHandlers,
  JobOptions,
  JobState,
  MountOptions,
  Scope,
  Subscription,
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
  /** No input for 30 minutes. Live updates pause so that the portal session can end. */
  idle: Event;
  /** Input after `idle`. Live updates continue. */
  active: Event;
}

/** Typed `addEventListener`. */
export interface Client {
  addEventListener<K extends keyof ClientEvents>(
    type: K,
    listener: (event: ClientEvents[K]) => void,
    options?: boolean | AddEventListenerOptions,
  ): void;
}

/** Calls the operations and jobs of one site and receives live updates. Create it once for each page. */
export class Client extends EventTarget {
  readonly #visitor: boolean;
  readonly #saved: SavedJobs;
  readonly #data: TabData | undefined;
  readonly #storage: ClientOptions['jobStorage'];
  readonly #tokens: TokenSource | undefined;
  readonly #transport: Transport;
  readonly #page: PageWatch;
  readonly #pace = new Pace();
  readonly #tabs: Tabs | undefined;
  /** One connection for the signed-in user (`''`) and one per active visitor job and key. */
  readonly #lives = new Map<string, Live>();
  #notifications: Notifications | undefined;
  #idle = false;
  #endingSession = false;
  /** Set once the client can never be used again. */
  #ended: PortaqorError | undefined;

  /** @internal */
  constructor(options: ClientOptions) {
    super();
    const { clientId, tokenProvider, sessionScope } = options;
    if (clientId !== undefined && (typeof clientId !== 'string' || !clientId.trim())) {
      throw new PortaqorError('invalid', 'Invalid portal client ID.');
    }
    if (sessionScope !== undefined && (typeof sessionScope !== 'string' || !sessionScope.trim())) {
      throw new PortaqorError('invalid', 'Use a nonempty session scope.');
    }
    if (tokenProvider !== undefined && (!clientId || typeof tokenProvider !== 'function')) {
      throw new PortaqorError('invalid', 'A token provider needs a client ID.');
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
        return this.#saved.owner!;
      });
      this.#tokens = new TokenSource(clientId, {
        mayRenew: () => this.#mayRenew(),
        turn: signal => this.#pace.turn('token', signal),
        // The answer to the last token request can arrive after `close`.
        known: user => {
          if (!this.#ended) {
            this.#saved.owner = user;
            this.#tabs?.announce(user);
          }
        },
        lost: (error, notify) => this.#lose(error, false, notify),
      }, tokenProvider);
      this.#tabs = new Tabs(base, options, user => {
        if (this.#tokens?.compare(user)) this.#lives.get('')?.wake(true);
      });
    }
    this.#transport = new Transport(base, information, this.#tokens);
    this.#page = new PageWatch({
      active: () => {
        if (this.#idle) {
          this.#idle = false;
          this.dispatchEvent(new Event('active'));
        }
        this.#lives.forEach(live => live.wake());
      },
      hidden: () => this.#lives.forEach(live => live.interrupt()),
      returned: stale => {
        // The user may have signed out in another tab meanwhile.
        this.#tokens?.check(stale ? 0 : times.tokenOnReturn);
        this.#lives.forEach(live => live.wake(stale));
      },
    });
  }

  /**
   * Runs an operation and returns its result.
   *
   * The result is undefined in one rare case: an earlier attempt of the same call has done the work, but its result was
   * too large to keep or belonged to a deleted record. Read the current state again.
   */
  async run<TResult = unknown>(name: string, input?: unknown, options: WorkOptions = {}): Promise<TResult | undefined> {
    const result = await this.#work(`/operations/${checkName(name)}`, input, options, readResult);
    return result as TResult | undefined;
  }

  /** Runs an operation that returns a file. Give the result to {@link saveFile}. */
  async download(name: string, input?: unknown, options: CallOptions = {}): Promise<File> {
    return this.#work(`/operations/${checkName(name)}`, input, options, readFile, '*/*');
  }

  /**
   * Starts a job. When the server allows one at a time and the user may see the one that runs already, that one is
   * returned, with {@link Job.existing}. A visitor who is not signed in gets a job with a key, which opens only this job.
   */
  async startJob<TResult = unknown>(type: string, input?: unknown, options: JobOptions = {}): Promise<Job<TResult>> {
    const { remember, key, file, ...limits } = options;
    if (this.#ended) throw this.#ended;
    limits.signal?.throwIfAborted();
    this.#transport.validateKey(key);
    const request: Request = { path: `/jobs/${checkName(type)}`, json: encodeInput(input ?? {}), key, file };
    const save = remember === undefined ? undefined : this.#saved.starting(remember, key ? { type, key } : undefined);
    let refused: (() => void) | undefined;
    if (save) request.sending = key => {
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
      if (!request.uncertain && !limits.signal?.aborted && error instanceof PortaqorError &&
          (error.code === 'conflict' || [400, 401, 403, 413, 415, 422, 429].includes(error.status))) {
        refused?.();
      }
      throw error;
    } finally {
      save?.(job);
    }
  }

  /**
   * Reopen a named job in the same site and session. A pending start is only looked up, never repeated.
   * Calls onPending before returning undefined if that start is still unresolved.
   */
  async resumeJob<TResult = unknown>(name: string, onPending?: () => void): Promise<Job<TResult> | undefined> {
    if (this.#ended) throw this.#ended;
    if (this.#tokens) await this.#tokens.get(times.tokenForCall);
    if (this.#ended) throw this.#ended;
    let handle = this.#saved.get(name);
    const start = handle?.start;
    if (start) {
      const { type, key } = start;
      const jobKey = this.#visitor ? key : undefined;
      try {
        const request = { path: `/job-starts/${checkName(type)}`, json: '{}', key, jobKey };
        const id = await this.#call(request, {}, async response =>
          response.status === 204 ? undefined : String((await readRecord(response))['id']));
        if (id !== undefined) {
          this.#saved.resolved(name, start, this.job(id, jobKey));
          this.#transport.recovered(type, key);
        }
      } catch (error) {
        if (error instanceof PortaqorError && error.code === 'denied') this.#saved.resolved(name, start);
        throw error;
      }
      handle = this.#saved.get(name);
    }
    if (handle?.start) {
      onPending?.();
      return undefined;
    }
    return handle?.id ? this.job<TResult>(handle.id, handle.key).rememberedAs(name) : undefined;
  }

  /** Forget a named job without cancelling it. Pass the handle to protect a newer job in the same slot. */
  forgetJob(name: string, job?: Job): void {
    if (!this.#ended) this.#saved.forget(name, job);
  }

  /**
   * Keep a value of the page in this tab, for the signed-in user only. Another user never gets it, and it is removed
   * at sign-out. Uses `jobStorage` unless you pass a storage, for example `() => sessionStorage`.
   */
  tabStore<T = unknown>(name: string, storage: (() => TabStorage) | undefined = this.#storage): TabStore<T> {
    if (!this.#data || !storage || typeof name !== 'string') {
      throw new PortaqorError('invalid', 'A tab store needs a name, storage and a portal client ID.');
    }
    return this.#data.store(name, storage);
  }

  /** A job that was started before. A visitor's job needs the key that {@link Client.startJob} returned with it. */
  job<TResult = unknown>(id: string, key?: string): Job<TResult> {
    return this.#job(id, key);
  }

  #job<TResult>(id: string, key: string | undefined, defer?: Request['defer'], existing?: boolean): Job<TResult> {
    return new Job(this, (request, limits, read) =>
      this.#call(defer ? { ...request, defer } : request, limits, read), id, key, existing);
  }

  /** The user's own jobs on this site: unfinished ones and those of the last 24 hours, newest first, at most 50. */
  async jobs(options: CallOptions = {}): Promise<JobState[]> {
    const { items } = await this.#call({ path: '/jobs' }, options, readRecord);
    if (!Array.isArray(items) || !items.every(isJobState)) {
      throw new PortaqorError('failed', 'Expected a job list.');
    }
    return items;
  }

  /** Calls the handlers whenever something that is followed changes. All calls of one page share one connection. */
  follow(topics: Topics, handlers: FollowHandlers): Subscription {
    if (this.#ended) {
      throw this.#ended;
    }
    const jobs = (topics.jobs ?? []).map(job => (typeof job === 'string' ? this.job(job) : job));
    if (jobs.some(job => !(job instanceof Job) || !job.belongsTo(this))) {
      throw new PortaqorError('invalid', 'Job belongs to another client.');
    }
    const scopes = (topics.scopes ?? []).map(({ name, key }): Scope => ({ name: checkName(name), key: String(key) }));
    const visitorJob = jobs.find(job => job.key !== undefined);
    const key = visitorJob?.key;
    const types = topics.notifications ?? [];
    if (!Array.isArray(types) || (types.length && typeof handlers.onMessage !== 'function')) {
      throw new PortaqorError('invalid', 'Supply notification types and onMessage.');
    }
    const notifications = [...new Set(types.map(checkName))];
    const messages = topics.messages === true || notifications.length > 0;
    if (jobs.length + scopes.length === 0 && !messages) {
      throw new PortaqorError('invalid', 'Nothing to follow.');
    }
    if ((key !== undefined || this.#visitor) && (key === undefined || jobs.length > 1 || scopes.length > 0 || messages)) {
      throw new PortaqorError('invalid', 'Visitors need one job and its key.');
    }
    return this.#live(visitorJob).follow(jobs.map(job => job.id), scopes, handlers, messages, notifications);
  }

  /** Follow a page or component, keep its data current and cancel its work on unmount. */
  mount<T = unknown>(topics: Topics, options: MountOptions<T>): View {
    return mount(this, topics, options);
  }

  /** End this client's session and forget saved jobs. The host still signs the user out. */
  endSession(): void {
    this.#lose(new PortaqorError('sign_in', 'Session ended.', { status: 401 }), true);
  }

  /** Ends every call and subscription and removes all listeners. The client cannot be used afterwards. */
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
      });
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
    if (!this.#page.idle || [...this.#lives.values()].some(live => live.busy)) {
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
    if (signedOut) this.#data?.clear();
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

/** Creates the client of a page. Nothing is sent before the first call. */
export function createClient(options: ClientOptions): Client {
  return new Client(options);
}

function baseAddress({ url, site }: ClientOptions): string {
  const { origin, pathname } = new URL(url);
  return `${origin}${pathname.replace(/\/+$/, '')}/v1/${checkName(site)}`;
}

/** Names become part of the address, so nothing else than a registered form may get there. */
function checkName(name: string): string {
  if (typeof name !== 'string' || !/^[a-z0-9][a-z0-9.-]{0,62}$/.test(name)) {
    throw new PortaqorError('invalid', 'Invalid name. Use 1 to 63 characters from a-z, 0-9, . and -.');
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
    throw new PortaqorError('invalid', 'Information exceeds 2 KB.');
  }
  return header;
}
