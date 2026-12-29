import type { ContractShape, Download, OpenJob, QueueWrite, ResumeJob, Run, StartJob } from './contract.ts';
import { codeOf, invalid, isPassing, PortaqorError } from './errors.ts';
import { BaseClient, checkName, type Connection, type Extensions } from './connection.ts';
import type { Job } from './job.ts';
import { mount } from './mount.ts';
import { Notifications } from './notifications.ts';
import { Queue, queueName } from './queue.ts';
import { SavedJobs } from './saved.ts';
import { TabData } from './store.ts';
import { sessionKey } from './tabs.ts';
import { orAborted, times } from './time.ts';
import { encodeInput, newKey, readRecord, readResult, type Request } from './transport.ts';
import type {
  ClientOptions,
  FollowHandlers,
  Following,
  JobsOptions,
  JobState,
  MountOptions,
  QueueOptions,
  ResumeOptions,
  TabStorage,
  TabStore,
  Topics,
  View,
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
   * names can be those of an earlier user of the tab only if `revealJobNamesBeforeSignIn` is true. `resumeJob` gives nobody a job of somebody else.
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

/** @internal The full client adds persistence, mounted views and notification delivery. */
export class PortaqorClient extends BaseClient {
  readonly #connection: Connection;
  readonly #saved: SavedJobs;
  readonly #data: TabData | undefined;
  readonly #storage: ClientOptions['jobStorage'];
  readonly #queueStorage: ClientOptions['jobStorage'];
  readonly #hideNames: boolean;
  readonly #queue: Queue | undefined;
  #notifications: Notifications | undefined;

  constructor(options: ClientOptions) {
    const { clientId, queueStorage = options.jobStorage, revealJobNamesBeforeSignIn = false } = options;
    if (typeof revealJobNamesBeforeSignIn !== 'boolean' ||
        (queueStorage !== undefined && queueStorage !== false && typeof queueStorage !== 'function')) throw invalid('Invalid client options.');
    let connection!: Connection;
    const extra: Extensions = {};
    super(options, shared => { connection = shared; return extra; });
    this.#connection = connection;
    const { base } = connection;
    this.#hideNames = !revealJobNamesBeforeSignIn;
    this.#queueStorage = queueStorage || undefined;
    extra.known = async user => {
      this.#saved.owner = user;
      // A page can queue and leave synchronously as soon as the first call returns.
      if (this.#storage || this.#queueStorage) await this.#data!.prepare(user).catch(() => undefined);
    };
    extra.wake = () => this.#wakeQueue();
    extra.subscribe = (...args) => {
      (this.#notifications ??= new Notifications(connection.transport, connection.pace)).subscribe(...args);
    };
    extra.pause = () => this.#notifications?.pause();
    extra.notify = () => this.#notifications?.notify();
    extra.clear = signedOut => {
      this.#saved.clear(signedOut);
      this.#data?.clear(signedOut);
      this.#notifications?.close();
      this.#notifications = undefined;
    };
    extra.remember = (name, type, request, signal, send) => this.#remember(name, type, request, signal, send);
    this.#saved = new SavedJobs(base, options);
    this.#storage = options.jobStorage;
    if (clientId !== undefined) {
      this.#data = new TabData(sessionKey('portaqor.tab', base, options), async () => {
        if (this.#connection.ended()) throw this.#connection.ended();
        await this.#connection.tokens!.get(times.tokenForCall);
        if (this.#connection.ended()) throw this.#connection.ended();
        return this.#saved.owner!;
      }, this.#storage);
    }
    if (this.#data && this.#queueStorage) {
      this.#queue = new Queue({
        send: ({ name, input }, key, checkExpiry) => this.#connection.call(
          { path: `/operations/${checkName(name)}`, json: encodeInput(input), key, checkExpiry }, {}, readResult),
        rest: (milliseconds, signal) => this.#connection.transport.rest(milliseconds, signal),
        hidden: () => this.#connection.page.hidden > 0,
      }, this.#data.store(queueName, this.#queueStorage), options.onQueueResult);
      // The page can still add its listeners before anything is sent.
      queueMicrotask(() => this.#wakeQueue());
    }
  }

  #wakeQueue(): void {
    if (!this.#connection.ended() && this.#queue && this.#data!.has(queueName, this.#queueStorage!)) this.#queue.wake();
  }

  async queue(name: string, input?: unknown, { expiresIn = 600 }: QueueOptions = {}): Promise<void> {
    if (this.#connection.ended()) throw this.#connection.ended();
    checkName(name);
    // What the page changes later is not part of the write.
    const copy = JSON.parse(encodeInput(input ?? {}));
    if (!this.#queue) throw invalid('Queue without storage or client ID.');
    return this.#queue.add(name, copy, expiresIn);
  }

  async #remember<TResult>(remember: string, type: string, request: Request, signal: AbortSignal | undefined,
    send: () => Promise<Job<TResult>>): Promise<Job<TResult>> {
    const { key } = request;
    const save = this.#saved.starting(remember, key ? { type, key } : undefined);
    let refused: (() => void) | undefined;
    if (this.#storage) request.sending = key => {
      refused = save(undefined, { type, key });
    };
    let job: Job<TResult> | undefined;
    try {
      job = await send();
      return job;
    } catch (error) {
      // A caller can still look up a lost answer on this page without enabling tab storage.
      if (!this.#storage && request.uncertain && request.key && !signal?.aborted) save(undefined, { type, key: request.key });
      if (!request.uncertain && !signal?.aborted && error instanceof PortaqorError &&
          (error.code === 'conflict' || [400, 401, 403, 413, 415, 422, 429].includes(error.status))) {
        refused?.();
      }
      throw error;
    } finally {
      save(job);
    }
  }

  async resumeJob<TResult = unknown>(name: string, options: ResumeOptions | (() => void) = {}): Promise<Job<TResult> | undefined> {
    let { wait, signal, onPending }: ResumeOptions = typeof options === 'function' ? { onPending: options } : options;
    for (let delay = times.resume; ; delay = Math.min(delay * 2, times.resumeMost)) {
      let pause = delay;
      try {
        const job = await this.#reopen<TResult>(name, signal);
        if (job !== 'pending') return job;
        onPending?.();
        onPending = undefined;
        if (!wait) return undefined;
      } catch (error) {
        if (!wait || signal?.aborted || !isPassing(error)) throw error;
        pause = Math.max(delay, (error.retryAfter ?? 0) * 1000);
      }
      await this.#connection.transport.rest(pause, signal);
    }
  }

  /** Distinguish an empty slot from a start the server has yet to confirm. */
  async #reopen<TResult>(name: string, signal?: AbortSignal): Promise<Job<TResult> | 'pending' | undefined> {
    if (this.#connection.ended()) throw this.#connection.ended();
    signal?.throwIfAborted();
    if (!this.#privateNames() && !this.#saved.names().includes(name)) return undefined;
    const token = this.#connection.tokens?.get(times.tokenForCall);
    await (signal && token ? orAborted(token, signal) : token);
    if (this.#connection.ended()) throw this.#connection.ended();
    const start = this.#saved.get(name)?.start;
    if (start) await this.#lookUp(name, start, signal);
    const handle = this.#saved.get(name);
    if (handle?.start) return 'pending';
    return handle?.id ? this.job<TResult>(handle.id, handle.key).rememberedAs(name) : undefined;
  }

  async #lookUp(name: string, start: { type: string; key: string }, signal: AbortSignal | undefined): Promise<void> {
    const { type, key } = start;
    const jobKey = !this.#connection.tokens ? key : undefined;
    try {
      const request = { path: `/job-starts/${checkName(type)}`, json: '{}', key, jobKey };
      const id = await this.#connection.call(request, { signal }, async response =>
        response.status === 204 ? undefined : String((await readRecord(response))['id']));
      if (id === undefined) return;
      this.#saved.resolved(name, start, this.job(id, jobKey));
      this.#connection.transport.recovered(type, key);
    } catch (error) {
      if (codeOf(error) === 'denied') this.#saved.resolved(name, start);
      throw error;
    }
  }

  #privateNames(): boolean {
    return this.#hideNames && !!this.#connection.tokens && !this.#connection.tokens.signedIn;
  }

  rememberedJobs(): string[] {
    return this.#connection.ended() || this.#privateNames() ? [] : this.#saved.names();
  }

  forgetJob(name: string, job?: Job<any, any, any>): void {
    if (!this.#connection.ended()) this.#saved.forget(name, job);
  }

  tabStore<T = unknown>(name: string, storage: (() => TabStorage) | undefined = this.#storage): TabStore<T> {
    if (!this.#data || !storage || typeof name !== 'string') {
      throw invalid('Tab store without name, storage or client ID.');
    }
    return this.#data.store(name, storage);
  }

  mount<T = unknown>(topics: Topics, options: MountOptions<T>): View {
    return mount(this, topics, options);
  }

  /** @internal Pass a key explicitly so the transport need not remember the text of an unanswered call. */
  async conversation(body: unknown, signal: AbortSignal, automatic: boolean, summary = false): Promise<Record<string, unknown>> {
    const path = summary ? '/conversation/unread' : '/conversation';
    if (automatic) {
      await this.#connection.pace.turn(path, signal);
      if (this.#connection.page.idle || this.#connection.page.hidden) throw new PortaqorError('idle', 'The view is paused.');
    }
    const defer = (seconds: number) => this.#connection.pace.defer(path, seconds);
    return this.#connection.call({ path, key: newKey(), json: encodeInput(body), defer }, { signal }, readRecord);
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
